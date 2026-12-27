using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Domain.DTOs;
using McpServerApps.Background;
using McpServerApps.Settings;
using McpServerApps.Store;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Tests.Integration.Fixtures;
using Xunit.Abstractions;

namespace Tests.Integration.AppsRunner;

// A check runs the working tree's background script twice, in the runner that will run it and as the
// check's person on its call token: from nothing, then from what that run saved. It shows what a real run
// would do, and leaves nothing of it. In real Chromium beside it, as every check is.
[Collection(AppsRunnerLanes.Checks)]
public class AppsBackgroundCheckTests(AppsRunnerContainer container, ITestOutputHelper output)
    : AppsBackgroundDriver(container, output)
{
    private const string FirstOf = "empty state";
    private const string SecondOf = "what run 1 saved";

    // An app never published, with nobody's notifications on: the script runs twice however many viewports
    // there are, the second from the first's own state, and all it did is in the report alone.
    [Fact]
    public async Task ACheck_RunsTheTreesScriptTwice_FromNothingAndThenFromWhatThatSaved_AndLeavesNothing()
    {
        await using var server = await RunningAsync(script: null);
        var app = await CreateAsync(server,
            """
            const before = await apps.state.get();
            console.warn('before', before);
            const { rows } = await apps.query('/sugary', 'select notes from meals');
            await apps.state.set({ looked: (before?.looked ?? 0) + 1 });
            await apps.notify({ title: `Look ${(before?.looked ?? 0) + 1}`, body: rows[0][0], path: '/today', tag: 'look' });
            await apps.fetch('https://elsewhere.example.org/').catch(() => {});
            await call('create', { filePath: '/notes/x.md', content: 'x' }).catch(() => {});
            """);

        var (exit, stdout, report) = await CheckAsync(server, "--viewport 800x600 --viewport 390x844");

        exit.ShouldBe(0, stdout);
        Runner.Runs.ShouldBe(2);
        var background = report["background"]!;
        background["script"]!.GetValue<string>().ShouldBe("background.js");
        background["error"].ShouldBeNull();
        var runs = background["runs"]!.AsArray();
        runs.Select(run => (run!["from"]!.GetValue<string>(), run["ended"]!.GetValue<string>()))
            .ShouldBe([(FirstOf, "done"), (SecondOf, "done")]);
        runs.Select(run => run!["console"]!.ToJsonString()).ShouldBe(
            ["""[{"type":"warn","text":"before null"}]""", """[{"type":"warn","text":"before { looked: 1 }"}]"""]);
        for (var i = 0; i < 2; i++)
        {
            runs[i]!["notifications"]!.AsArray().ShouldHaveSingleItem()!.ToJsonString().ShouldBe(
                $$"""{"operation":"notify","title":"Look {{i + 1}}","body":"her lentils","path":"/today","tag":"look","mocked":true}""");
            runs[i]!["refusedCalls"]!.AsArray().Select(call => (call!["call"]!.GetValue<string>(), call["errorCode"]!.GetValue<string>()))
                .ShouldBe([("fetch", "permission_denied"), ("create", "permission_denied")]);
            stdout.ShouldContain($"mocked notification: Look {i + 1}: her lentils");
        }

        stdout.ShouldContain($"- background.js, run 1 (from {FirstOf}): done in ");
        stdout.ShouldContain(" s of its 30 s, 1 console line, 2 refused calls, 1 mocked notification");
        stdout.ShouldContain($"- background.js, run 2 (from {SecondOf}): done in ");
        background["limit"]!.GetValue<string>().ShouldBe("00:00:30");
        runs.ShouldAllBe(run => TimeSpan.Parse(run!["took"]!.GetValue<string>()) > TimeSpan.Zero && run["warning"] == null);
        stdout.ShouldContain("refused call: fetch: permission_denied: ");

        Push.Sent.ShouldBeEmpty();
        string[] kept = [server.Store.StateFile(app), server.Store.NotifiedFile(app), server.Store.ChoicesFile(app), server.Store.ErrorsFile(app)];
        kept.Where(File.Exists).ShouldBeEmpty();
        string[] never = ["eyJ", AppsServer.Her.UserId, AppsServer.Her.TenantId, app.Id, "porch", AppsServer.AppsDomain];
        never.Where(secret => Runner.SentToRunner.Any(message => message.Contains(secret, StringComparison.OrdinalIgnoreCase))).ShouldBeEmpty();
    }

    // A script that logs on every row fills what a report keeps before the line that says what broke.
    [Fact]
    public async Task AnErrorPastWhatAReportKeepsOfAScriptsConsole_IsInIt()
    {
        await using var server = await RunningAsync(script: null);
        await CreateAsync(server, "for (let i = 0; i < 250; i++) console.log(`row ${i}`);\nconsole.error('no rows for today');");

        var (_, stdout, report) = await CheckAsync(server);

        var console = report["background"]!["runs"]![0]!["console"]!.AsArray();
        console.Count.ShouldBe(200, stdout);
        console[0]!["text"]!.GetValue<string>().ShouldBe("row 0");
        console[^1]!.ToJsonString().ShouldBe("""{"type":"error","text":"no rows for today"}""");
    }

    // What her own runs remember, and how often they told her, are neither read nor changed by a check, whose
    // script is the tree's and not what is served.
    [Fact]
    public async Task ACheck_NeitherReadsNorChangesWhatRealRunsKeep()
    {
        await using var server = await RunningAsync("await apps.state.set('the real one');\nawait apps.notify({ title: 'Real', body: 'real' });");
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        await PassAsync(_interval);
        var app = (await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single();
        string kept() => File.ReadAllText(server.Store.StateFile(app)) + File.ReadAllText(server.Store.NotifiedFile(app))
                                                                      + File.ReadAllText(server.Store.ChoicesFile(app));
        var before = kept();
        before.ShouldContain("the real one");
        await WriteAsync(server, "console.log(await apps.state.get());\nawait apps.state.set('the check\\'s');\nawait apps.notify({ title: 'Checked' });");

        var (exit, stdout, report) = await CheckAsync(server, app: "freezer");

        exit.ShouldBe(0, stdout);
        report["background"]!["runs"]!.AsArray().Select(run => run!["console"]![0]!["text"]!.GetValue<string>()).ShouldBe(["null", "the check's"]);
        kept().ShouldBe(before);
        Told().ShouldBe([("her-phone", "real")]);
    }

    // What tells only once somebody has picked a level can be reached: both runs read what the app says a
    // check starts with, and never what she really picked.
    [Theory]
    [InlineData(null, "null", 0)]
    [InlineData("""{"low":90}""", """{"low":90}""", 1)]
    public async Task BothRuns_ReadWhatTheAppSaysACheckStartsWith_AndNeverHerOwn(string? file, string read, int told)
    {
        await using var server = await RunningAsync(
            """
            const picked = await apps.settings.get();
            console.log(JSON.stringify(picked));
            if (picked && 85 < picked.low) await apps.notify({ title: 'Low' });
            """);
        var host = Share(server);
        (await server.PostAsync(host, "/_settings/set", "{\"low\":100}", server.SessionFor(AppsServer.Her, host)))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        if (file is not null)
        {
            await server.CreateAsync(AppsServer.Her, "/freezer/checks/settings.json", file);
        }

        var (exit, stdout, report) = await CheckAsync(server, app: "freezer");

        exit.ShouldBe(0, stdout);
        var runs = report["background"]!["runs"]!.AsArray();
        runs.Select(run => run!["console"]![0]!["text"]!.GetValue<string>()).ShouldBe([read, read]);
        runs.ShouldAllBe(run => run!["notifications"]!.AsArray().Count == told);
        Push.Sent.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("console.log('first');\nthrow new TypeError('broken');", "threw", "threw", FirstOf)]
    [InlineData("if (await apps.state.get()) Deno.exit(0);\nawait apps.state.set(1);", "done", "died", SecondOf)]
    [InlineData("await apps.state.set(1);\nawait new Promise((done) => setTimeout(done, 1e6));", "deadline", "deadline", FirstOf)]
    public async Task AFailedRun_FailsTheCheck_AndIsInItsReport_NotTheAppsErrors(string script, string first, string second, string secondFrom)
    {
        await using var server = await RunningAsync(script: null,
            configure: s => s with { Background = s.Background with { Deadline = TimeSpan.FromSeconds(2) } });
        var app = await CreateAsync(server, script);

        var (exit, stdout, report) = await CheckAsync(server);

        exit.ShouldBe(1, stdout);
        report["background"]!["runs"]!.AsArray().Select(run => (run!["from"]!.GetValue<string>(), run["ended"]!.GetValue<string>()))
            .ShouldBe([(FirstOf, first), (secondFrom, second)]);
        if (first != "done")
        {
            stdout.ShouldContain($"run 2 (from {FirstOf}, since run 1 did not end as it should)");
        }

        if (first == "threw")
        {
            var error = report["background"]!["runs"]![0]!["error"]!;
            error["name"]!.GetValue<string>().ShouldBe("TypeError");
            error["message"]!.GetValue<string>().ShouldBe("broken");
            error["stack"]!.GetValue<string>().ShouldContain("(background.js:2:7)");
            error["stack"]!.GetValue<string>().ShouldNotContain("bootstrap");
            stdout.ShouldContain("threw: TypeError: broken (background.js:2:7)");
        }

        File.Exists(server.Store.ErrorsFile(app)).ShouldBeFalse();
    }

    // From four fifths of the limit a run is warned of, and the check passes all the same: a run at that
    // speed may well be over it somewhere else.
    [Theory]
    [InlineData(3999, false)]
    [InlineData(4000, true)]
    public async Task ARunCloseToItsLimit_IsWarnedOf_AndPasses(int ms, bool warned)
    {
        Runner.Rewriting = said => Regex.Replace(said, "\"ms\":\\d+", $"\"ms\":{ms}");
        await using var server = await RunningAsync(script: null,
            configure: s => s with { Background = s.Background with { Deadline = TimeSpan.FromSeconds(5) } });
        await CreateAsync(server, "console.log('quick');");

        var (exit, stdout, report) = await CheckAsync(server);

        exit.ShouldBe(0, stdout);
        var runs = report["background"]!["runs"]!.AsArray();
        runs.Select(run => TimeSpan.Parse(run!["took"]!.GetValue<string>())).ShouldAllBe(took => took == TimeSpan.FromMilliseconds(ms));
        runs.ShouldAllBe(run => (run!["warning"] != null) == warned);
        stdout.Contains("warning: it took ").ShouldBe(warned, stdout);
        stdout.Contains("close to the 5 s a run has").ShouldBe(warned, stdout);
    }

    // One that runs out of time fails the check, which names the limit and what it was waiting on, or that it
    // was waiting on nothing: so it is its own code, and not somebody else's, that is looked at.
    [Theory]
    [InlineData("for (;;) {}", 1, "failed: it ran out of the 1 s a run has, waiting on no call")]
    [InlineData("apps.query('/sugary', 'select 1');", 30, "failed: it ran out of the 30 s a run has, waiting on query")]
    public async Task ARunOutOfTime_FailsTheCheck_NamingTheLimitAndWhatItWaitedOn(string script, int seconds, string said)
    {
        // A loop is out of its time whatever the machine's speed. A call may not be made by then, so that one
        // is said to be once it has been.
        Runner.Rewriting = script.StartsWith("for", StringComparison.Ordinal) ? null : RecordingRunner.OutOfTime;
        var (silent, answersNothing) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
            var app = builder.Build();
            app.Run(context => Task.Delay(Timeout.Infinite, context.RequestAborted).ContinueWith(_ => { }));
            return app;
        });
        await using var _ = answersNothing;
        await using var server = await RunningAsync(script: null, configure: s => s with
        {
            AgentUrl = $"http://127.0.0.1:{silent}",
            Background = s.Background with { Deadline = TimeSpan.FromSeconds(seconds) }
        });
        await CreateAsync(server, script);

        var (exit, stdout, report) = await CheckAsync(server);

        exit.ShouldBe(1, stdout);
        report["background"]!["runs"]!.AsArray().ShouldAllBe(run => run!["ended"]!.GetValue<string>() == "deadline");
        stdout.ShouldContain(said);
        stdout.ShouldNotContain("warning: it took ");
    }

    // Judged as on the timer, its own count standing for the day's, and nobody's real one touched.
    [Fact]
    public async Task ACheckedScriptsNotifications_AreJudged_AndLimited()
    {
        await using var server = await RunningAsync(script: null,
            configure: s => s with { Notifications = s.Notifications with { PerViewerPerDay = 3 } });
        var app = await CreateAsync(server,
            """
            for (const said of [{ title: 'One' }, { title: 'Away', path: '//evil.example/' }, { body: 'untitled' }, { title: 'Two' }]) {
              await apps.notify(said).then((told) => console.log(told), (error) => console.log(error.errorCode, 'freesAt' in error.envelope));
            }
            """);

        var (exit, stdout, report) = await CheckAsync(server);

        exit.ShouldBe(0, stdout);
        var runs = report["background"]!["runs"]!.AsArray();
        runs.Select(run => string.Join(" ", run!["notifications"]!.AsArray().Select(n => n!["title"]!.GetValue<string>()))).ShouldBe(["One Two", "One"]);
        runs[0]!["console"]![0]!["text"]!.GetValue<string>().ShouldBe("{ devices: 1, mocked: true }");
        runs[1]!["console"]![3]!["text"]!.GetValue<string>().ShouldBe("quota_exceeded true");
        runs.Select(run => run!["refusedCalls"]!.AsArray().Count).ShouldBe([2, 3]);
        File.Exists(server.Store.NotifiedFile(app)).ShouldBeFalse();
    }

    // The check's two runs wait for the one under way, which goes on to its end, and then go together ahead
    // of what else the timer has waiting.
    [Fact]
    public async Task AChecksRuns_WaitForTheOneUnderWay_AndGoAheadOfTheTimersWaiting()
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new ConcurrentQueue<string>();
        Runner.FromRunner = async said =>
        {
            if (JsonNode.Parse(said)?["name"]?.GetValue<string>() is { } name && name.StartsWith("at ", StringComparison.Ordinal))
            {
                order.Enqueue(name);
                if (order.Count == 1)
                {
                    reached.SetResult();
                    await go.Task;
                }
            }
        };
        await using var server = await RunningAsync(script: null,
            configure: s => s with { Background = s.Background with { Deadline = TimeSpan.FromHours(1), CallTimeout = TimeSpan.FromHours(1) } });
        foreach (var slug in new[] { "timer-1", "timer-2" })
        {
            var timed = await CreateAsync(server, $"await call('at {slug}', {{}}).catch(() => {{}});\nawait apps.notify({{ title: 'x', body: '{slug}' }});", slug: slug);
            (await server.ExecAsync(AppsServer.Her, $"/{slug}", "./publish"))["exitCode"]!.GetValue<int>().ShouldBe(0);
            var host = server.Published(slug, timed.Id);
            await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), slug);
        }

        await CreateAsync(server, "await call('at check', {}).catch(() => {});");
        Runner.Down = true;
        await PassAsync(_interval);
        Runner.Down = false;
        var passing = PassAsync(_poll);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var checking = CheckAsync(server);
        var turns = server.Services.GetRequiredService<RunnerTurns>();
        await Eventually.Until(() => turns.Waiting == 1, "the check to wait for the runner");
        Clock.Advance(TimeSpan.FromSeconds(12));
        go.SetResult();
        var (exit, stdout, report) = await checking;
        await passing;

        exit.ShouldBe(0, stdout);
        // The seconds passed may reach another time of either app's, so what comes after these is no matter.
        order.Skip(1).Take(3).ShouldBe(["at check", "at check", order.First() == "at timer-1" ? "at timer-2" : "at timer-1"]);
        Told().Select(told => told.Body).Distinct().ShouldBe(["timer-1", "timer-2"], ignoreOrder: true);
        Runner.MostAtOnce.ShouldBe(1);
        report["background"]!["waited"]!.GetValue<string>().ShouldBe("00:00:12");
        stdout.ShouldContain("waited 12 s for the apps runner");
    }

    // Ahead of one of the timer's already in line, too.
    [Fact]
    public async Task AChecksRuns_GoAheadOfATimersRunThatAskedFirst()
    {
        var order = new ConcurrentQueue<string>();
        Runner.FromRunner = said =>
        {
            if (JsonNode.Parse(said)?["name"]?.GetValue<string>() is { } name && name.StartsWith("at ", StringComparison.Ordinal))
            {
                order.Enqueue(name);
            }

            return Task.CompletedTask;
        };
        await using var server = await RunningAsync("await call('at timer', {}).catch(() => {});");
        var host = Share(server);
        await TurnOnAsync(server, host, server.SessionFor(AppsServer.Her, host), "her-phone");
        await CreateAsync(server, "await call('at check', {}).catch(() => {});");
        var turns = server.Services.GetRequiredService<RunnerTurns>();
        var held = await turns.ForTheTimerAsync(CancellationToken.None);
        var passing = PassAsync(_interval);
        await Eventually.Until(() => turns.Waiting == 1, "the timer's run to wait for the runner");
        var checking = CheckAsync(server);
        await Eventually.Until(() => turns.Waiting == 2, "the check to wait behind it");

        held.Dispose();
        var (exit, stdout, _) = await checking;
        await passing;

        exit.ShouldBe(0, stdout);
        order.Take(3).ShouldBe(["at check", "at check", "at timer"]);
    }

    // No process ready for it in the runner's few seconds is the machine's doing and none of the script's: a timer's
    // run is made again later, and a check, whose author waits for it, asks again there and then. A runner that
    // can start none is still told.
    [Theory]
    [InlineData(1, 3, 0)]
    [InlineData(int.MaxValue, 6, 1)]
    public async Task ARunNoProcessWasStartedFor_IsAskedForAgain_ThoughNotForEver(int unstarted, int asked, int expected)
    {
        var left = unstarted;
        Runner.Rewriting = said => said.Contains("\"type\":\"end\"") && left-- > 0 ? """{"type":"end","outcome":"unstarted"}""" : said;
        await using var server = await RunningAsync(script: null);
        await CreateAsync(server, "const nothing = 0;");
        var before = Runner.Runs;

        var (exit, stdout, report) = await CheckAsync(server);

        exit.ShouldBe(expected, stdout);
        (Runner.Runs - before).ShouldBe(asked);
        report["background"]!["runs"]!.AsArray().Select(run => run!["ended"]!.GetValue<string>())
            .ShouldAllBe(ended => ended == (expected == 0 ? "done" : "unstarted"));
    }

    // Waiting and running are both within the check's own deadline, and the report says which of its runs
    // that cut short, keeping what it had said, and which it left unstarted.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AtTheChecksDeadline_ARunIsCutShort_OrNeverStarted(bool underWay)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Runner.FromRunner = said =>
        {
            if (!said.Contains("\"hold\""))
            {
                return Task.CompletedTask;
            }

            reached.SetResult();
            return Task.Delay(Timeout.Infinite);
        };
        await using var server = await RunningAsync(script: null,
            configure: s => s with { Background = s.Background with { Deadline = TimeSpan.FromHours(1), CallTimeout = TimeSpan.FromHours(1) } });
        await CreateAsync(server, "console.log('got this far');\nawait apps.read('/nowhere/x').catch(() => {});\nawait call('hold', {});");
        var turns = server.Services.GetRequiredService<RunnerTurns>();
        var held = underWay ? null : await turns.ForTheTimerAsync(CancellationToken.None);

        var checking = CheckAsync(server);
        if (underWay)
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        else
        {
            await Eventually.Until(() => turns.Waiting == 1, "the check to wait for the runner");
        }

        Clock.Advance(server.Settings.Checks.Deadline);
        var (exit, stdout, report) = await checking;
        held?.Dispose();

        exit.ShouldBe(1, stdout);
        report["deadlineHit"]!.GetValue<bool>().ShouldBeTrue();
        var runs = report["background"]!["runs"]!.AsArray();
        runs.Select(run => run!["ended"]!.GetValue<string>()).ShouldBe(underWay ? ["cut short", "never started"] : ["never started", "never started"]);
        runs[0]!["console"]!.AsArray().Select(line => line!["text"]!.GetValue<string>()).ShouldBe(underWay ? ["got this far"] : []);
        runs[0]!["refusedCalls"]!.AsArray().Count.ShouldBe(underWay ? 1 : 0);
        stdout.ShouldContain(underWay ? "cut short" : "never started");
        // Given back whatever became of it.
        (await turns.ForTheTimerAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10))).Dispose();
    }

    public enum Unrunnable
    {
        NoRunner,
        RunnerDown,
        NoScript
    }

    // A script that could not be run is not one that passed; the page is checked all the same.
    [Theory]
    [InlineData(Unrunnable.NoRunner, "no apps runner")]
    [InlineData(Unrunnable.RunnerDown, "unreachable")]
    [InlineData(Unrunnable.NoScript, "background.js")]
    public async Task AScriptThatCannotBeRun_FailsTheCheck_AndSaysWhy(Unrunnable why, string says)
    {
        await using var server = await RunningAsync(script: null,
            configure: s => why == Unrunnable.NoRunner ? s with { Background = s.Background with { Runner = "" } } : s);
        await CreateAsync(server, why == Unrunnable.NoScript ? null : "console.log('never');");
        Runner.Down = why == Unrunnable.RunnerDown;

        var (exit, stdout, report) = await CheckAsync(server);

        exit.ShouldBe(1, stdout);
        Runner.Runs.ShouldBe(0);
        stdout.ShouldContain(says);
        report["viewports"]![0]!["screenshot"]!.GetValue<string>().ShouldNotBeNullOrEmpty();
    }

    // The runner, and not the keys to notify with, is what a check needs: what it would tell is refused, as a
    // page's is.
    [Fact]
    public async Task WithoutPushKeys_ItStillRuns_AndNotifiesNobody()
    {
        await using var server = await RunningAsync(script: null, configure: s => s with { WebPush = new WebPushConfig() });
        await CreateAsync(server, "await apps.notify({ title: 'x' }).catch((error) => console.log(error.errorCode));");

        var (exit, stdout, report) = await CheckAsync(server);

        exit.ShouldBe(0, stdout);
        report["background"]!["runs"]![0]!["console"]![0]!["text"]!.GetValue<string>().ShouldBe("unsupported_operation");
        report["background"]!["runs"]![0]!["notifications"]!.AsArray().ShouldBeEmpty();
    }

    [Fact]
    public async Task AnAppWithNoScript_IsCheckedAsEver()
    {
        await using var server = await RunningAsync(script: null);

        var (exit, stdout, report) = await CheckAsync(server, app: "freezer");

        exit.ShouldBe(0, stdout);
        Runner.Runs.ShouldBe(0);
        report["background"].ShouldBeNull();
        stdout.ShouldNotContain("run 1");
    }

    private static async Task<(int Exit, string Stdout, JsonNode Report)> CheckAsync(
        AppsServer server, string arguments = "--viewport 800x600", string app = "porch")
    {
        var answer = await server.ExecAsync(AppsServer.Her, $"/{app}", $"./check {arguments}");
        var built = (await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single(a => a.Slug == app);
        var report = Path.Combine(server.Store.ChecksDirectory(built), "latest", "report.json");
        return (answer["exitCode"]!.GetValue<int>(), answer["stdout"]!.GetValue<string>() + answer["stderr"]!.GetValue<string>(),
            JsonNode.Parse(await File.ReadAllTextAsync(report))!);
    }

    // An app of its own, only ever in its tree.
    private static async Task<BuiltApp> CreateAsync(
        AppsServer server, string? script, Action<JsonObject>? change = null, string slug = "porch")
    {
        var manifest = new JsonObject
        {
            ["name"] = slug, ["accentColor"] = "#2f7d6d", ["description"] = "Checked.", ["reads"] = new JsonArray("/sugary"),
            ["background"] = new JsonObject { ["script"] = "background.js", ["everyMinutes"] = EveryMinutes }
        };
        change?.Invoke(manifest);
        await server.CreateAsync(AppsServer.Her, $"/{slug}/app.json", manifest.ToJsonString());
        await server.CreateAsync(AppsServer.Her, $"/{slug}/index.html", "<h1>Porch</h1>");
        if (script is not null)
        {
            await server.CreateAsync(AppsServer.Her, $"/{slug}/background.js", script);
        }

        return (await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single(app => app.Slug == slug);
    }
}