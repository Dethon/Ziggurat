using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using McpServerApps.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;
using Xunit.Abstractions;

namespace Tests.Integration.AppsRunner;

// Many people's background scripts over one runner: spread over their intervals, one at a time, households
// in turn, each at most once waiting, and nothing that is slow, stuck or down holding the rest up for good.
[Collection(AppsRunnerLanes.Turns)]
public class AppsBackgroundTurnsTests(AppsRunnerContainer container, ITestOutputHelper output)
    : AppsBackgroundDriver(container, output)
{
    [Fact]
    public async Task RunsAreSpreadOverTheirInterval_AndAsTheyWereAfterARestart()
    {
        const int hour = 60;
        var copy = Copy();
        Dictionary<string, int> before;
        await using (var server = await RunningAsync(script: null))
        {
            for (var i = 0; i < 6; i++)
            {
                await OnAsync(server, AppsServer.Her, $"app-{i}", hour);
            }

            var shared = await PublishAsync(server, AppsServer.Her, "shared", hour);
            server.Spaces.Share(AppsServer.Her.TenantId, shared.Id, approved: new());
            await TurnOnAsync(server, shared.Host, server.SessionFor(AppsServer.Her, shared.Host), PhoneOf(AppsServer.Her));
            await TurnOnAsync(server, shared.Host, server.SessionFor(AppsServer.Him, shared.Host), PhoneOf(AppsServer.Him));

            before = await MinutesAsync(hour);
            CopyDirectory(server.Settings.StoragePath, copy);
        }

        before.Count.ShouldBe(8);
        before.Values.Distinct().Count().ShouldBeGreaterThan(2, "eight in the same two minutes of an hour is no spread");

        await using var again = await RestartedAsync(copy);
        again.Spaces.Share(AppsServer.Her.TenantId,
            (await again.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single(app => app.Slug == "shared").Id,
            approved: new());
        (await MinutesAsync(hour)).ShouldBe(before, ignoreOrder: true);
    }

    // However many of its times go by while a run is under way, or the server is down, one is owed at most;
    // and no run ever starts beside another.
    [Fact]
    public async Task TimesMissed_AreNotMadeUp()
    {
        var copy = Copy();
        await using (var server = await RunningAsync(script: null, configure: Patient))
        {
            await OnAsync(server, AppsServer.Her, "slow");
            Once("\"notify\"", () =>
            {
                Clock.Advance(_interval * 3);
                return Task.CompletedTask;
            });

            await PassAsync(_interval);
            Runner.Runs.ShouldBe(2);
            await PassAsync(_interval);
            Runner.Runs.ShouldBe(3);
            CopyDirectory(server.Settings.StoragePath, copy);
        }

        Clock.Advance(_interval * 3);
        await using var again = await RestartedAsync(copy);
        await PassAsync(_interval);

        Runner.Runs.ShouldBe(4);
        Runner.MostAtOnce.ShouldBe(1);
    }

    [Fact]
    public async Task AsLongAsTheRunnerIsAway_EachRunWaitsOnce()
    {
        await using var server = await RunningAsync(script: null);
        for (var i = 0; i < 3; i++)
        {
            await OnAsync(server, AppsServer.Her, $"app-{i}");
        }

        Runner.Down = true;
        await PassAsync(_interval * 3);
        Runner.Down = false;
        await PassAsync(_poll);

        Told().Select(told => told.Body).ShouldBe(["app-0", "app-1", "app-2"], ignoreOrder: true);
        Runner.MostAtOnce.ShouldBe(1);
    }

    // With a household's whole backlog waiting, what comes due for another household meanwhile goes after at
    // most one more of them.
    [Fact]
    public async Task HouseholdsTakeTurns()
    {
        await using var server = await RunningAsync(script: null, configure: Patient);
        for (var i = 0; i < 6; i++)
        {
            await OnAsync(server, AppsServer.Her, $"app-{i}");
        }

        var next = await PublishAsync(server, AppsServer.Neighbour, "next-door");
        Runner.Down = true;
        await PassAsync(_interval);
        Runner.Down = false;
        Once("\"notify\"", async () =>
        {
            await TurnOnAsync(server, next.Host, server.SessionFor(AppsServer.Neighbour, next.Host),
                PhoneOf(AppsServer.Neighbour));
            Clock.Advance(_interval);
        });

        await PassAsync(_poll);

        var order = Told().Select(told => told.Body).ToList();
        // Once saw nobody told at all: none asked of the runner is a poll that tried nothing, any is one that never ran.
        order.ShouldContain("next-door", $"{Runner.Runs} asked of the runner, told {string.Join(", ", order)}");
        order.IndexOf("next-door").ShouldBeLessThanOrEqualTo(2);
        order.Distinct().Count().ShouldBe(7, "nobody's was left out");
    }

    // A run is judged when it starts, not when it came due.
    [Fact]
    public async Task AWaitingRun_IsJudgedWhenItStarts()
    {
        await using var server = await RunningAsync(script: null);
        var ended = await OnAsync(server, AppsServer.Neighbour, "ended", session: "ended-session");
        await OnAsync(server, AppsServer.Her, "standing");
        Runner.Down = true;
        await PassAsync(_interval);

        SignIns.End("ended-session");
        Runner.Down = false;
        await PassAsync(_poll);

        Told().Select(told => told.Body).ShouldBe(["standing"]);
        Runner.Runs.ShouldBe(1);
        Phones.Of(AppsServer.Neighbour).ShouldBeEmpty();
        (await StatusAsync(server, ended.Host, server.SessionFor(AppsServer.Neighbour, ended.Host))).ShouldBe("webchat");
    }

    // Each run is the runner's whole limit, so one that keeps running out of time runs less and less often, at
    // times of its own all the same, until another version is published. Somebody else's app is not slowed.
    [Fact]
    public async Task AScriptThatKeepsRunningOutOfTime_RunsLessAndLessOften_UntilAnotherIsPublished()
    {
        // Kept for a failure to say what happened: it once saw four runs, not five (one run in some twenty-five
        // of the suite, never in 120 of its own), which a first run that found nothing to do, or a runner busy for
        // five polls, would give. A run's "ended as" is Information.
        var logs = new CapturingLoggerProvider(LogLevel.Information);
        await using var server = await RunningAsync(script: null,
            services: services => services.AddSingleton<ILoggerProvider>(logs));
        await OnAsync(server, AppsServer.Her, "slow", script: "console.log('slow run');");
        await OnAsync(server, AppsServer.Neighbour, "quick");

        var minutes = await SlowRunsMinutesAsync(80);

        minutes.Zip(minutes.Skip(1)).Select(pair => pair.Second - pair.First).ShouldBe([5, 10, 20, 40],
            $"runs at minutes {string.Join(", ", minutes)}, {Runner.Runs} asked of the runner, {Told().Count} told; the server said: "
            + string.Join(" | ", logs.Messages.Where(said => said.Contains("background", StringComparison.OrdinalIgnoreCase)
                || said.Contains("could not", StringComparison.OrdinalIgnoreCase) || said.Contains("failed", StringComparison.OrdinalIgnoreCase))));
        Told().Count.ShouldBe(80 / EveryMinutes);

        await server.CreateAsync(AppsServer.Her, "/slow/background.js", "console.log('slow run'); // another", overwrite: true);
        (await server.ExecAsync(AppsServer.Her, "/slow", "./publish"))["exitCode"]!.GetValue<int>().ShouldBe(0);
        (await SlowRunsMinutesAsync(2 * EveryMinutes)).Count.ShouldBe(2);
    }

    // Each push is given up on before its call's own time is out, so no one call is seen to stall, and a few
    // of them are all of a run's time: an outage all the same.
    [Fact]
    public async Task ADeviceThatHangs_SlowsNoScript()
    {
        await using var server = await RunningAsync(script: null);
        await OnAsync(server, AppsServer.Her, "slow",
            script: "console.log('slow run'); await apps.notify({ title: 'Told', body: 'told' }).catch(() => {});");
        Phones.Of(AppsServer.Her).ToList().ForEach(device => Push.Hanging.Add(device));
        Push.WhenHeld = () => Clock.Advance(server.Settings.Background.PushTimeout);

        (await SlowRunsMinutesAsync(40)).Count.ShouldBeGreaterThanOrEqualTo(40 / EveryMinutes);
        Push.Held.ShouldBeGreaterThan(0);
    }

    // Nothing is kept of somebody who turned them off, so on again they start as anybody does.
    [Fact]
    public async Task TurnedOffAndOnAgain_ASlowedScriptIsNotSlowedStill()
    {
        await using var server = await RunningAsync(script: null);
        var (_, host) = await OnAsync(server, AppsServer.Her, "slow", script: "console.log('slow run');");
        (await SlowRunsMinutesAsync(40)).Count.ShouldBe(4);
        var hers = server.SessionFor(AppsServer.Her, host);

        await TurnOffAsync(server, host, hers);
        await PassAsync(_poll);
        await TurnOnAsync(server, host, hers, PhoneOf(AppsServer.Her));

        (await SlowRunsMinutesAsync(EveryMinutes)).Count.ShouldBe(1);
    }

    // A run with nobody else waiting costs its household nothing, so once others do, theirs waits its turn alone.
    [Fact]
    public async Task ASlowRunNobodyWaitedFor_IsNotHeldAgainstItsHousehold()
    {
        await using var server = await RunningAsync(script: null, configure: Patient);
        await OnAsync(server, AppsServer.Her, "slow");
        Once("\"notify\"", () =>
        {
            Clock.Advance(TimeSpan.FromSeconds(30));
            return Task.CompletedTask;
        });
        await PassAsync(_interval);
        var before = Told().Count;
        before.ShouldBeGreaterThan(0);

        for (var i = 0; i < 4; i++)
        {
            await OnAsync(server, AppsServer.Neighbour, $"quick-{i}");
        }

        Runner.Down = true;
        await PassAsync(_interval);
        Runner.Down = false;
        await PassAsync(_poll);

        Told().Skip(before).Select(told => told.Body).ToList().IndexOf("slow").ShouldBeInRange(0, 1);
    }

    // A run of theirs costs a household what it took, so with one's slow and another's quick, all the quick
    // ones that are waiting go before the next that is slow.
    [Fact]
    public async Task HouseholdsShareTheRunnersTime_SoTheQuickOnesGoBeforeTheNextSlowOne()
    {
        await using var server = await RunningAsync(script: null, configure: Patient);
        for (var i = 0; i < 3; i++)
        {
            await OnAsync(server, AppsServer.Her, $"slow-{i}");
            await OnAsync(server, AppsServer.Neighbour, $"quick-{i}");
        }

        Runner.Down = true;
        await PassAsync(_interval);
        Runner.Down = false;
        // Each of the slow ones takes ten seconds, as the server's clock has it.
        Runner.FromRunner = said =>
        {
            if (said.Contains("\"notify\"") && said.Contains("slow-"))
            {
                Clock.Advance(TimeSpan.FromSeconds(10));
            }

            return Task.CompletedTask;
        };
        await PassAsync(_poll);

        // Those that were waiting, once each: the time that passed may have reached another of some app's times.
        var order = Told().Select(told => told.Body).Distinct().Select(app => app.Split('-')[0]).ToList();
        order.Count(app => app == "slow").ShouldBe(3);
        order.Count.ShouldBe(6);
        order.Skip(order.IndexOf("slow") + 1).Take(order[0] == "slow" ? 3 : 2).ShouldAllBe(app => app == "quick");
    }

    // The runner already running something has run none of this one, which stays waiting rather than failing
    // until its next time, here most of an hour away.
    [Fact]
    public async Task WhileTheRunnerIsBusy_ARunStaysWaiting()
    {
        const int hour = 60;
        await using var server = await RunningAsync(script: null);
        await OnAsync(server, AppsServer.Her, "waiting", hour);
        await using (var other = await ScriptRun.StartAsync(Container.Address, "await call('until', {});", TimeSpan.FromSeconds(30)))
        {
            await PassAsync(TimeSpan.FromMinutes(hour));
            Runner.Runs.ShouldBeGreaterThan(0);
            Told().ShouldBeEmpty();
            (await other.EndAsync())["outcome"]!.GetValue<string>().ShouldBe("done");
        }

        // Its next time of its own is in the hour after, so told in a minute is the one that waited, unless
        // it is told again before then.
        await PassAsync(_poll);
        Told().Select(told => told.Body).ShouldBe(["waiting"]);
    }

    public enum Stalls
    {
        BeforeItAnswers,
        MidRun
    }

    // The time is held here too, on the server's own clock: a runner that stops answering, dialled or with a
    // script under way, costs its own run and no other's.
    [Theory]
    [InlineData(Stalls.BeforeItAnswers, 10)]
    [InlineData(Stalls.MidRun, 45)]
    public async Task ARunnerThatStopsAnswering_HoldsNothingUpForGood(Stalls when, int seconds)
    {
        await using var server = await RunningAsync(script: null);
        await OnAsync(server, AppsServer.Her, "app-0");
        await OnAsync(server, AppsServer.Her, "app-1");
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task stall()
        {
            stalled.TrySetResult();
            return Task.Delay(Timeout.Infinite);
        }

        if (when == Stalls.BeforeItAnswers)
        {
            Runner.Dialled = () =>
            {
                Runner.Dialled = null;
                return stall();
            };
        }
        else
        {
            Once("\"notify\"", stall);
        }

        var passing = PassAsync(_interval);
        await stalled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var held = TimeSpan.FromSeconds(seconds);
        await Clock.AdvancePastLiveAsync(held, held);
        await passing;
        await PassAsync(_interval);

        Told().Select(told => told.Body).Distinct().ShouldBe(["app-0", "app-1"], ignoreOrder: true);
    }

    [Fact]
    public async Task ARunThatStartsLaterThanItsWholeInterval_IsLogged_WithTheAppAlone()
    {
        var logs = new CapturingLoggerProvider(LogLevel.Information);
        await using var server = await RunningAsync(script: null,
            services: services => services.AddSingleton<ILoggerProvider>(logs));
        var late = await OnAsync(server, AppsServer.Her, "late", session: "a-session-of-hers");
        IEnumerable<string> saying() => logs.Messages.Where(message => message.Contains("later than its whole interval"));

        await PassAsync(_interval);
        Told().Count.ShouldBe(1);
        saying().ShouldBeEmpty();

        Runner.Down = true;
        await PassAsync(_interval * 3);
        saying().ShouldBeEmpty("it has not started yet");
        Runner.Down = false;
        await PassAsync(_poll);

        Told().Count.ShouldBe(2);
        saying().Count().ShouldBe(1);
        saying().Single().ShouldContain(late.Id);
        string[] never = [AppsServer.Her.UserId, AppsServer.Her.TenantId, "phone-of", "a-session-of-hers", "push.example.org"];
        never.Where(said => logs.Messages.Any(message =>
            message.Contains("later than its whole interval") && message.Contains(said))).ShouldBeEmpty();
    }

    // What the dashboard shows of the timer: each run that ran, under its household, with nothing of whose it
    // was, what it read or what it told.
    [Fact]
    public async Task EachRunThatRan_IsOneEventOfItsHousehold_WithNothingOfThePersonOrWhatItDid()
    {
        var metrics = new RecordingMetricsPublisher();
        await using var server = await RunningAsync(script: null, configure: Patient,
            services: services => services.AddSingleton<IMetricsPublisher>(metrics));
        var app = await OnAsync(server, AppsServer.Her, "watch", session: "a-session-of-hers",
            script: "console.log('a word of hers'); await apps.notify({ title: 'A word of hers' }); throw new Error('a word of hers');");
        IReadOnlyList<BackgroundRunEvent> runs() => [.. metrics.Published.OfType<BackgroundRunEvent>()];
        // Longer than it can be late, so neither is taken for the other.
        var took = _interval * 4;
        Once("\"notify\"", () =>
        {
            Clock.Advance(took);
            return Task.CompletedTask;
        });

        Runner.Down = true;
        await PassAsync(_interval);
        runs().ShouldBeEmpty("none of it has run");
        Runner.Down = false;
        await PassAsync(_poll);

        var run = runs()[0];
        run.TenantId.ShouldBe(AppsServer.Her.TenantId);
        run.App.ShouldBe($"watch-{app.Id}");
        run.Outcome.ShouldBe("threw");
        run.DurationMs.ShouldBe((long)took.TotalMilliseconds);
        run.DelayMs.ShouldBeInRange((long)_poll.TotalMilliseconds, (long)(_interval + _poll).TotalMilliseconds);
        string[] never = [AppsServer.Her.UserId, "a-session-of-hers", "phone-of", "a word of hers", "A word of hers"];
        var said = JsonSerializer.Serialize<MetricEvent>(run);
        never.Where(said.Contains).ShouldBeEmpty();

        var ran = runs().Count;
        server.Feature.On = false;
        await PassAsync(_interval);
        runs().Count.ShouldBe(ran, "a run judged to be none is none");
    }

    // What a run came to, its state or its failure, may not be kept, as with the disk full. It ran all the same.
    [Theory]
    [InlineData("await apps.state.set(1);", "done")]
    [InlineData("throw new Error('broken');", "threw")]
    public async Task ARunThatCouldNotBeKept_IsOneAllTheSame(string script, string outcome)
    {
        var metrics = new RecordingMetricsPublisher();
        await using var server = await RunningAsync(script: null,
            services: services => services.AddSingleton<IMetricsPublisher>(metrics));
        await OnAsync(server, AppsServer.Her, "watch", script: script);
        var app = (await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single(kept => kept.Slug == "watch");
        Directory.CreateDirectory(outcome == "done" ? server.Store.StateFile(app) : server.Store.ErrorsFile(app));

        await PassAsync(_interval);

        metrics.Published.OfType<BackgroundRunEvent>().ShouldHaveSingleItem().Outcome.ShouldBe(outcome);
    }

    // A run makes so many calls and no more, each one past them refused with the limit's name.
    [Fact]
    public async Task ARunsCalls_AreBounded()
    {
        await using var server = await RunningAsync(
            """
            for (let i = 0; i < 6; i++) await apps.state.get().catch(() => {});
            """, configure: s => s with { Background = s.Background with { MaxCalls = 4 } });
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");

        await PassAsync(_interval);

        var answers = Runner.SentToRunner.Where(sent => sent.Contains("\"answer\"")).Select(sent => JsonNode.Parse(sent)!).ToList();
        answers.Select(answer => answer["error"]?["errorCode"]?.GetValue<string>())
            .ShouldBe([null, null, null, null, "quota_exceeded", "quota_exceeded"]);
        answers[^1]["error"]!["message"]!.GetValue<string>().ShouldContain("4 calls");
    }

    // The server's own holds on a run's time and each call's outlast what a test advances by while one is under way.
    private static AppsSettings Patient(AppsSettings settings) => settings with
    {
        Background = settings.Background with { Deadline = TimeSpan.FromHours(1), CallTimeout = TimeSpan.FromHours(1) }
    };

    // Once, as the runner says something holding this, before it is passed on.
    private void Once(string holding, Func<Task> act)
    {
        var acted = 0;
        Runner.FromRunner = said => said.Contains(holding) && Interlocked.Exchange(ref acted, 1) == 0 ? act() : Task.CompletedTask;
    }

    // The minute of the interval each app told each person in.
    private async Task<Dictionary<string, int>> MinutesAsync(int minutes)
    {
        var told = new Dictionary<string, int>();
        for (var minute = 0; minute < minutes; minute++)
        {
            var before = Told().Count;
            await PassAsync(_poll);
            foreach (var (device, app) in Told().Skip(before))
            {
                told.Add($"{app} {device}", minute);
            }
        }

        return told;
    }

    // The minute, of so many passed one at a time, of each run that says it is the slow one's, each of which is
    // then ended as one out of its time.
    private async Task<List<int>> SlowRunsMinutesAsync(int minutes)
    {
        var (runs, slow) = (0, false);
        Runner.FromRunner = said =>
        {
            if (said.Contains("slow run"))
            {
                Interlocked.Increment(ref runs);
                Volatile.Write(ref slow, true);
            }

            return Task.CompletedTask;
        };
        Runner.Rewriting = said =>
        {
            var ended = Volatile.Read(ref slow) ? RecordingRunner.OutOfTime(said) : said;
            Volatile.Write(ref slow, Volatile.Read(ref slow) && ended == said);
            return ended;
        };
        var ran = new List<int>();
        for (var minute = 0; minute < minutes; minute++)
        {
            await PassAsync(_poll);
            ran.AddRange(Enumerable.Repeat(minute, Interlocked.Exchange(ref runs, 0)));
        }

        return ran;
    }

    // An app of its own whose script tells its slug, or does what is said, its author having its notifications on.
    private async Task<(string Id, string Host)> OnAsync(
        AppsServer server, Account author, string slug, int everyMinutes = EveryMinutes, string session = "accounts-session-1",
        string? script = null)
    {
        var app = await PublishAsync(server, author, slug, everyMinutes, script);
        (await TurnOnAsync(server, app.Host, server.SessionFor(author, app.Host, session), PhoneOf(author))).StatusCode.ShouldBe(HttpStatusCode.OK);
        return app;
    }

    private static async Task<(string Id, string Host)> PublishAsync(
        AppsServer server, Account author, string slug, int everyMinutes = EveryMinutes, string? script = null)
    {
        await server.CreateAsync(author, $"/{slug}/app.json",
            new JsonObject
            {
                ["name"] = slug, ["accentColor"] = "#abc", ["description"] = "Tells its name.",
                ["background"] = new JsonObject { ["script"] = "background.js", ["everyMinutes"] = everyMinutes }
            }.ToJsonString());
        await server.CreateAsync(author, $"/{slug}/index.html", $"<p>{slug}</p>");
        await server.CreateAsync(author, $"/{slug}/background.js", script ?? $"await apps.notify({{ title: 'Told', body: '{slug}' }});");
        (await server.ExecAsync(author, $"/{slug}", "./publish"))["exitCode"]!.GetValue<int>().ShouldBe(0);
        var id = (await server.Store.ListAsync(author.TenantId, CancellationToken.None)).Single(app => app.Slug == slug).Id;
        return (id, server.Published(slug, id));
    }

    // One each, which every app of theirs tells.
    private static string PhoneOf(Account person) => $"phone-of-{person.UserId}";

    private static string Copy() => Path.Combine(Path.GetTempPath(), "apps-tests", Guid.NewGuid().ToString("N"));

    private Task<AppsServer> RestartedAsync(string storage) => StartAsync(
        s => s with
        {
            StoragePath = storage,
            AgentUrl = Agent.Address,
            Background = s.Background with { Runner = Runner.Address, Poll = _poll, Deadline = TimeSpan.FromSeconds(30) }
        },
        services: services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock)));
}