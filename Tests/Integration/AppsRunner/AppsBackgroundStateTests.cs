using Domain.DTOs.Channel;
using McpServerApps.Background;
using McpServerApps.Store;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.AppsRunner;

// What a background script remembers between runs: one value for each person and app, kept only when a run
// ends normally, and gone once the app's notifications end for that person, whatever becomes of their devices.
[Collection(AppsRunnerLanes.Checks)]
public class AppsBackgroundStateTests(AppsRunnerContainer container) : AppsBackgroundDriver(container)
{
    // Tells its viewer what it remembered, then remembers something else.
    private const string TellsWhatItKept =
        """
        const before = await apps.state.get();
        await apps.state.set({ kept: 'remembered' });
        await apps.notify({ title: 'Before', body: JSON.stringify(before) });
        """;

    private const string Remembered = """{"kept":"remembered"}""";

    [Fact]
    public async Task AScript_TellsAChangeOnce_AndNeitherAFirstLookNorWhatIsTheSame()
    {
        await using var server = await RunningAsync(
            """
            const { rows } = await apps.query('/sugary', 'select notes from meals order by notes');
            const now = rows.map((row) => row[0]);
            const before = await apps.state.get();
            if (before && JSON.stringify(before) !== JSON.stringify(now)) await apps.notify({ title: 'Changed', body: now.join(', ') });
            await apps.state.set(now);
            """);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        await PassAsync(Interval * 2);
        Runner.Runs.ShouldBe(2);
        Told().ShouldBeEmpty();

        await SaveMealAsync(AppsServer.Her, "more lentils");
        await PassAsync(Interval * 2);

        Runner.Runs.ShouldBe(4);
        Told().ShouldBe([("her-phone", "her lentils, more lentils")]);
    }

    // Only whole JSON within its bound is kept, and what is refused leaves what was there, for this run and
    // the next.
    [Fact]
    public async Task WhatIsNoJson_OrTooLarge_IsRefused_AndTheOldValueStays()
    {
        await using var server = await RunningAsync(
            """
            const seen = [JSON.stringify(await apps.state.get())];
            await apps.state.set('x'.repeat(65534));
            await apps.state.set({ n: 1 });
            const circular = {};
            circular.self = circular;
            for (const value of ['x'.repeat(65535), '€'.repeat(30000), undefined, circular, 10n, 'x'.repeat(2_000_000)]) {
              try {
                await apps.state.set(value);
                seen.push('kept');
              } catch (error) {
                seen.push([error instanceof apps.CallError, error.operation === 'state.set', error.errorCode].join());
              }
            }
            for (const args of [{ json: 'not json' }, { json: 5 }, { json: '1', person: 'user-him' }, null]) {
              try { await call('state.set', args); seen.push('kept'); } catch (error) { seen.push(error.errorCode); }
            }
            seen.push(JSON.stringify(await apps.state.get()));
            for (const [i, line] of seen.entries()) await apps.notify({ title: `${i}`, body: line });
            """);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        await PassAsync(Interval);
        Told().Select(told => told.Body).ShouldBe(
        [
            "null", .. Enumerable.Repeat("true,true,invalid_argument", 6), .. Enumerable.Repeat("invalid_argument", 4), """{"n":1}"""
        ]);

        await PassAsync(Interval);
        Told()[12].Body.ShouldBe("""{"n":1}""");
    }

    public enum Ends
    {
        Throwing,
        Exiting,
        PastItsTime,
        Disconnected
    }

    // A run that ends any other way leaves what the last whole one kept: the first keeps 'first', the second
    // sets another and ends badly, and the third tells what there is.
    [Theory]
    [InlineData(Ends.Throwing, "throw new Error('after setting it');")]
    [InlineData(Ends.Exiting, "Deno.exit(0);")]
    [InlineData(Ends.PastItsTime, "await new Promise((done) => setTimeout(done, 1e6));")]
    [InlineData(Ends.Disconnected, "await call('cut', {});")]
    public async Task ARunThatEndsAnyOtherWay_LeavesTheOldValueWhole(Ends how, string ending)
    {
        Runner.FromRunner = said => said.Contains("\"cut\"") ? throw new IOException($"{how}") : Task.CompletedTask;
        await using var server = await RunningAsync(
            $$"""
              const { rows } = await apps.query('/sugary', 'select count(*) from meals');
              const run = Number(rows[0][0]);
              if (run === 1) await apps.state.set('first');
              if (run === 2) { await apps.state.set('second'); {{ending}} }
              if (run === 3) await apps.notify({ title: 'Kept', body: await apps.state.get() });
              """, configure: s => s with { Background = s.Background with { Deadline = TimeSpan.FromSeconds(2) } });
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        await PassAsync(Interval);
        await SaveMealAsync(AppsServer.Her, "second");
        await PassAsync(Interval);
        await SaveMealAsync(AppsServer.Her, "third");
        // The runner may still be ending the script it was cut off from, and busy for the next.
        await PassAsync(Interval * 2);

        Told().ShouldNotBeEmpty();
        Told().ShouldAllBe(told => told.Body == "first");
    }

    // The server stopping ends the run under way, and keeps nothing of it.
    [Fact]
    public async Task StoppingTheServer_EndsItsRun_AndKeepsNothingOfIt()
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Runner.FromRunner = said =>
        {
            if (said.Contains("\"reached\""))
            {
                reached.TrySetResult();
            }

            return Task.CompletedTask;
        };
        await using var server = await RunningAsync(
            """
            await apps.state.set('never kept');
            await call('reached', {}).catch(() => {});
            await new Promise((done) => setTimeout(done, 1e6));
            """);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        var passing = PassAsync(Interval);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var poller = server.Services.GetServices<IHostedService>().OfType<BackgroundPoller>().Single();
        await poller.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        poller.ExecuteTask!.IsCompleted.ShouldBeTrue();
        File.Exists(server.Store.StateFile(await AppAsync(server))).ShouldBeFalse();
        passing.IsCompleted.ShouldBeFalse("no poll comes after it");
    }

    // With nobody told, the call fails, so a script that tells before it remembers tries again at its next run.
    [Fact]
    public async Task WhenNoDeviceTookIt_TheScriptTriesAgainAtItsNextRun()
    {
        await using var server = await RunningAsync(
            """
            if (await apps.state.get() === null) {
              await apps.notify({ title: 'Once', body: 'told' });
              await apps.state.set('told');
            }
            """);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        Push.Fails = _ => new HttpRequestException("the push service is down");
        await PassAsync(Interval);
        Push.Fails = null;
        await PassAsync(Interval * 2);

        Runner.Runs.ShouldBe(3);
        Told().ShouldBe([("her-phone", "told")]);
    }

    // Each person's is their own, kept apart from all that is committed, served, listed or counted.
    [Fact]
    public async Task EachPersonsState_IsTheirOwn_AndInNothingOfTheApps()
    {
        await using var server = await RunningAsync(
            """
            const mine = await apps.state.get();
            if (mine !== null) await apps.notify({ title: 'Mine', body: mine });
            else await apps.state.set((await apps.query('/sugary', 'select notes from meals')).rows[0][0]);
            """);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Him, host), "his-phone");
        var app = await AppAsync(server);
        var (size, listed) = (server.Store.SizeOf(app), await server.GlobAsync(AppsServer.Her, "**", "/freezer"));

        await PassAsync(Interval);

        (await File.ReadAllTextAsync(server.Store.StateFile(app))).ShouldContain("his paella");
        server.Store.SizeOf(app).ShouldBe(size);
        (await server.GlobAsync(AppsServer.Her, "**", "/freezer")).ShouldBe(listed);
        Directory.EnumerateFiles(server.Store.Repository(app).WorkTree, "*", SearchOption.AllDirectories)
            .Where(file => File.ReadAllText(file).Contains("paella")).ShouldBeEmpty();

        await PassAsync(Interval);
        Told().ShouldBe([("her-phone", "her lentils"), ("his-phone", "his paella")], ignoreOrder: true);
    }

    // JSON may spell half of a character (a string cut through an emoji), and no text holds one. Anything that
    // has one is refused as the call is made, so nothing is kept that a later run could not be given; and
    // printed, it is the replacement character. Either way the run goes on.
    [Fact]
    public async Task HalfACharacter_IsRefusedInACall_AndReplacedWherePrinted()
    {
        await using var server = await RunningAsync(
            """
            const half = '🎉'.slice(0, 1), said = [];
            const attempt = (what) => what.then((value) => said.push(JSON.stringify(value ?? null)), (error) => said.push(`${error.name} ${error.errorCode}`));
            console.log('printed', half);
            await attempt(apps.state.set({ [half]: 1 }));
            await attempt(apps.state.set(`cut ${half}`));
            await attempt(apps.state.get());
            await attempt(apps.notify({ title: half }));
            await attempt(apps.query('/sugary', `select '${half}'`));
            await attempt(apps.state.set('a whole 🎉, and a spelled \\ud83d'));
            await attempt(apps.state.get());
            await apps.notify({ title: 'Said', body: said.join(' | ') });
            """);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        await PassAsync(Interval);

        Told().ShouldHaveSingleItem().Body.ShouldBe(
            "CallError invalid_argument | CallError invalid_argument | null | NotificationError invalid_argument | "
            + "ReadError invalid_argument | null | \"a whole 🎉, and a spelled \\\\ud83d\"");
        (await File.ReadAllTextAsync(server.Store.StateFile(await AppAsync(server)))).ShouldContain("a whole");
        File.Exists(server.Store.ErrorsFile(await AppAsync(server))).ShouldBeFalse();
    }

    // A run that ended before a call of its own was answered did not do what it set out to, so what it set is
    // not kept, and the next run tries again; its author is told which call it was.
    [Fact]
    public async Task EndingBeforeItsNotificationIsAnswered_Fails_AndKeepsNothing()
    {
        await using var server = await RunningAsync(
            "apps.notify({ title: 'Not waited for', body: 'x' });\nawait apps.state.set('kept too soon');");
        var host = Share(server);
        var app = await AppAsync(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        // The run is judged first, and then the notification, which is held until the script has ended.
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var judged = 0;
        SignIns.Renewing = () => Interlocked.Increment(ref judged) == 1 ? Task.CompletedTask : ended.Task;
        Runner.FromRunner = said =>
        {
            if (said.Contains("\"type\":\"end\""))
            {
                ended.TrySetResult();
            }

            return Task.CompletedTask;
        };

        await PassAsync(Interval);

        Runner.Runs.ShouldBe(1);
        judged.ShouldBeGreaterThan(1, "the notification was being judged");
        File.Exists(server.Store.StateFile(app)).ShouldBeFalse();
        (await File.ReadAllTextAsync(server.Store.ErrorsFile(app))).ShouldContain("answered: notify. ");
    }

    // Once they are off for somebody, what was remembered of them goes, and turning them on again starts anew.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TurningThemOff_OrLosingTheApp_ForgetsWhatWasRemembered(bool turningOff)
    {
        await using var server = await RunningAsync(TellsWhatItKept);
        var host = Share(server);
        var app = await AppAsync(server);
        var his = server.SessionFor(AppsServer.Him, host);
        await TurnOnAsync(server, host, his, "his-phone");
        await PassAsync(Interval * 2);
        Told().Select(told => told.Body).ShouldBe(["null", Remembered]);

        if (turningOff)
        {
            await TurnOffAsync(server, host, his);
        }
        else
        {
            server.Spaces.Unshare(AppsServer.Her.TenantId);
            await PassAsync(Interval);
            Share(server);
        }

        (await File.ReadAllTextAsync(server.Store.StateFile(app))).ShouldNotContain("remembered");
        await TurnOnAsync(server, host, his, "his-phone");
        await PassAsync(Interval);

        Told().Skip(2).Select(told => told.Body).ShouldBe(["null"]);
    }

    public enum LostBy
    {
        SomebodyElseOnIt,
        TheSessionEnding,
        ThePushService
    }

    // A device is WebChat's, and losing the last turns nothing off: no run is made, what was remembered is
    // kept, and the next device goes on from it.
    [Theory]
    [InlineData(LostBy.SomebodyElseOnIt)]
    [InlineData(LostBy.TheSessionEnding)]
    [InlineData(LostBy.ThePushService)]
    public async Task LosingTheLastDevice_HoweverItGoes_KeepsWhatWasRemembered_ForTheNext(LostBy how)
    {
        await using var server = await RunningAsync(TellsWhatItKept);
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Him, host, "his-session"), "his-phone");
        await PassAsync(Interval);

        switch (how)
        {
            case LostBy.SomebodyElseOnIt:
                Phones.Add(AppsServer.Her, Endpoint("his-phone"), "accounts-session-1");
                break;
            case LostBy.TheSessionEnding:
                SignIns.End("his-session");
                await PassAsync(Interval);
                break;
            case LostBy.ThePushService:
                Push.Gone.Add(Endpoint("his-phone"));
                await PassAsync(Interval);
                break;
        }

        Phones.Of(AppsServer.Him).ShouldBeEmpty();
        var runs = Runner.Runs;
        await PassAsync(Interval * 2);
        Runner.Runs.ShouldBe(runs, "there is nowhere to tell them");
        Phones.Add(AppsServer.Him, Endpoint("his-laptop"), "his-newer-session");
        await PassAsync(Interval);

        Told().ShouldBe([("his-phone", "null"), ("his-laptop", Remembered)]);
    }

    public enum Meanwhile
    {
        Off,
        OffAndOnAgain,
        Deleted
    }

    // A run under way keeps nothing for somebody who turned notifications off meanwhile, on again or not, nor
    // for an app deleted meanwhile, which it does not bring back.
    [Theory]
    [InlineData(Meanwhile.Off)]
    [InlineData(Meanwhile.OffAndOnAgain)]
    [InlineData(Meanwhile.Deleted)]
    public async Task ARunUnderWay_BringsNothingBack(Meanwhile what)
    {
        await using var server = await RunningAsync(
            """
            const before = await apps.state.get();
            await apps.state.set('brought back');
            await call('meanwhile', {}).catch(() => {});
            if (before !== null) await apps.notify({ title: 'Before', body: before });
            """);
        var host = Share(server);
        var app = await AppAsync(server);
        var hers = server.SessionFor(AppsServer.Her, host);
        await TurnOnAsync(server, host, hers, "her-phone");
        var happened = false;
        Runner.FromRunner = async said =>
        {
            if (!said.Contains("\"meanwhile\"") || happened)
            {
                return;
            }

            happened = true;
            if (what == Meanwhile.Deleted)
            {
                await server.Store.DeleteAsync(app);
                return;
            }

            await TurnOffAsync(server, host, hers);
            if (what == Meanwhile.OffAndOnAgain)
            {
                await TurnOnAsync(server, host, hers, "her-phone");
            }
        };

        await PassAsync(Interval);

        happened.ShouldBeTrue();
        Directory.Exists(Path.GetDirectoryName(server.Store.StateFile(app))).ShouldBe(what != Meanwhile.Deleted);
        if (what != Meanwhile.Deleted)
        {
            (File.Exists(server.Store.StateFile(app)) ? await File.ReadAllTextAsync(server.Store.StateFile(app)) : "")
                .ShouldNotContain("brought back");
        }

        await PassAsync(Interval);
        Told().ShouldBeEmpty();
        Runner.Runs.ShouldBe(what == Meanwhile.OffAndOnAgain ? 2 : 1);
    }

    private static async Task<BuiltApp> AppAsync(AppsServer server) =>
        (await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single();
}