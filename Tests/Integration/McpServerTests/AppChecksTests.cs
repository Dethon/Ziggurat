using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.Sugary;
using Domain.Tools;
using McpServerApps.Checks;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerSugary.Store;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// A check as the agent runs one: `./check` in an app's directory on the /apps mount, the preview loaded in
// the apps server's own headless Chromium as the person whose turn ran it, and what it saw read back from
// /apps/<slug>/.checks/latest/ with the file tools. Real Chromium, in process, on the fixture's apps
// domain (apps.test, no .localhost name), so the secure context the check gives the preview is its own.
// Launched here unless a case names a browser server: the deployment's runs in a container of its own.
public sealed class AppChecksTests(PlaywrightBrowserServer browserServer) : IClassFixture<PlaywrightBrowserServer>
{
    private static readonly string[] _defaultShots = ["1280x800.png", "390x844.png"];

    // Far past what a check takes, so a loaded machine never reads as a check stopped at its deadline:
    // only the deadline's own case runs to one.
    private static readonly TimeSpan _generous = TimeSpan.FromMinutes(2);

    private static Task<AppsServer> StartAsync(
        Func<AppsSettings, AppsSettings>? configure = null, Action<IServiceCollection>? services = null) =>
        AppsServer.StartAsync(s =>
        {
            var generous = s with { Checks = s.Checks with { Deadline = _generous } };
            return configure?.Invoke(generous) ?? generous;
        }, services);

    // Checks held open by HeldAgent: theirs alone on the given clock (the server's sessions and assertions keep the
    // machine's), and a held read let wait as long as a check may, since the agent's own 30 s answered it while
    // another check's browser was still starting on a loaded machine.
    private static Action<IServiceCollection> HeldChecksOn(TimeProvider clock) => s =>
    {
        s.AddSingleton(sp => ActivatorUtilities.CreateInstance<AppChecks>(sp, clock));
        s.AddHttpClient<AgentCalls>(client => client.Timeout = _generous);
    };

    [Fact]
    public async Task ACheck_ShowsThePreviewAtAPhoneAndADesktop_AndReportsEach()
    {
        await using var server = await StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html",
            "<!doctype html><html lang=\"en\"><head><title>Glucose</title></head><body><h1>Glucose today</h1></body></html>");

        var ran = await server.ExecAsync(AppsServer.Her, "/glucose", "./check");

        ran["exitCode"]!.GetValue<int>().ShouldBe(0, ran.ToJsonString());
        ran["stdout"]!.GetValue<string>().ShouldContain("/glucose/.checks/latest/");
        (await server.GlobAsync(AppsServer.Her, "*", "/glucose/.checks/latest"))
            .ShouldBe([.. _defaultShots.Select(s => $"/glucose/.checks/latest/{s}"), "/glucose/.checks/latest/icon-512.png",
                "/glucose/.checks/latest/icon-64.png", "/glucose/.checks/latest/report.json"], ignoreOrder: true);
        foreach (var shot in _defaultShots)
        {
            (await BytesAsync(server, $"/glucose/.checks/latest/{shot}"))[..8]
                .ShouldBe(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, shot);
        }

        var report = await ReportAsync(server, "glucose");
        report["deadlineHit"]!.GetValue<bool>().ShouldBeFalse();
        var viewports = report["viewports"]!.AsArray();
        viewports.Select(v => v!["screenshot"]!.GetValue<string>()).ShouldBe(["390x844.png", "1280x800.png"]);
        viewports.ShouldAllBe(v => v!["accessibility"]!.GetValue<string>().Contains("heading \"Glucose today\" [level=1]"));
    }

    // A check of one assertion file runs that file alone, so the agent never moves the others out of
    // checks/ and back (an app build lost track of one it had moved); a name no file has is refused,
    // naming the files there are.
    [Fact]
    public async Task ACheckOfOnlySomeAssertionFiles_RunsThoseAlone()
    {
        await using var server = await StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<!doctype html><title>Glucose</title><h1>Glucose</h1>");
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/one.js", "return 'one';");
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/two.js", "return 'two';");
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/three.js", "throw new Error('three');");

        var ran = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600 --only two.js --only checks/one.js");
        var unknown = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --only four.js");

        ran["exitCode"]!.GetValue<int>().ShouldBe(0, ran.ToJsonString());
        (await ReportAsync(server, "glucose"))["viewports"]![0]!["assertions"]!.AsArray()
            .Select(a => a!["file"]!.GetValue<string>()).ShouldBe(["checks/one.js", "checks/two.js"]);
        unknown["exitCode"]!.GetValue<int>().ShouldBe(2, unknown.ToJsonString());
        unknown["stderr"]!.GetValue<string>().ShouldContain("four.js is not in checks/: one.js, three.js, two.js");
    }

    // The screenshot before the assertions shows the page as it loads; an assertion that drives it
    // somewhere (a story read to its end) is seen too, in a second one taken after them.
    [Fact]
    public async Task AViewportWhoseAssertionsRan_IsShownAfterThemToo()
    {
        await using var server = await StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<!doctype html><title>Glucose</title><h1>Glucose</h1>");
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/drive.js", "document.body.style.background = 'red'; return 'driven';");

        await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");

        (await ReportAsync(server, "glucose"))["viewports"]![0]!["screenshotAfter"]!.GetValue<string>().ShouldBe("800x600-after.png");
        (await BytesAsync(server, "/glucose/.checks/latest/800x600-after.png"))[..4].ShouldBe(new byte[] { 0x89, 0x50, 0x4E, 0x47 });
    }

    // What a page gets wrong reaches the agent before the person: an error it logs or throws, a request
    // answered 404, and what its content policy refused, each with what it was about.
    [Fact]
    public async Task ACheck_ReportsConsoleErrors_FailedRequests_AndPolicyViolations()
    {
        await using var server = await StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html",
            """<!doctype html><html lang="en"><head><title>Glucose</title><script type="module" src="/main.js"></script></head><body><h1>Glucose</h1><img alt="chart" src="https://charts.example.org/today.png"></body></html>""");
        await server.CreateAsync(AppsServer.Her, "/glucose/main.js",
            """
            console.error('the glucose curve did not draw');
            await fetch('/data/missing.json');
            throw new Error('nothing to show');
            """);

        var ran = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");

        var viewport = (await ReportAsync(server, "glucose"))["viewports"]!.AsArray().Single()!;
        var console = viewport["console"]!.AsArray();
        console.ShouldContain(c => c!["type"]!.GetValue<string>() == "error"
                                   && c["text"]!.GetValue<string>() == "the glucose curve did not draw");
        // What went wrong is in the check's own output, so a fix needs no read of the report.
        var stdout = ran["stdout"]!.GetValue<string>();
        // A console line says where it came from, the preview's own paths by path alone: Chromium's line for
        // a failed load names no address in its text.
        stdout.ShouldMatch(@"console error at /main\.js:\d+:\d+: the glucose curve did not draw");
        stdout.ShouldMatch(@"console error at /data/missing\.json: Failed to load resource: [^\n]*404");
        stdout.ShouldContain("uncaught: ");
        stdout.ShouldContain("nothing to show");
        stdout.ShouldContain("failed request: GET ");
        stdout.ShouldContain("/data/missing.json: 404");
        stdout.ShouldContain("policy violation: img-src https://charts.example.org/today.png");
        console.ShouldContain(c => c!["type"]!.GetValue<string>() == "uncaught"
                                   && c["text"]!.GetValue<string>().Contains("nothing to show"));
        viewport["failedRequests"]!.AsArray().ShouldContain(r => r!["url"]!.GetValue<string>().EndsWith("/data/missing.json")
                                                                 && r["status"]!.GetValue<int>() == 404);
        var violation = viewport["policyViolations"]!.AsArray().ShouldHaveSingleItem()!;
        violation["directive"]!.GetValue<string>().ShouldBe("img-src");
        violation["blockedUri"]!.GetValue<string>().ShouldBe("https://charts.example.org/today.png");
        // The page's library reported its throw too, on the check's own session: answered, and kept nowhere
        // but in this report.
        viewport["failedRequests"]!.AsArray().ShouldNotContain(r => r!["url"]!.GetValue<string>().EndsWith("/_errors"));
        (await server.GlobAsync(AppsServer.Her, "**/errors")).ShouldBeEmpty();
    }

    // An app's own assertions run in the page, against what it rendered: one that returns passes with
    // what it returned, one that throws fails with what it threw, and one that does not parse fails too.
    // Their outcome is the exit code.
    [Fact]
    public async Task EachAssertionFile_RunsInThePage_AndReportsPassOrFailWithItsMessage()
    {
        await using var server = await StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html",
            """<!doctype html><html lang="en"><head><title>Glucose</title><script type="module" src="/main.js"></script></head><body><ul id="meals"></ul></body></html>""");
        await server.CreateAsync(AppsServer.Her, "/glucose/main.js",
            "document.getElementById('meals').innerHTML = '<li>lentils</li><li>paella</li>';");
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/meals.js",
            """
            const meals = document.querySelectorAll('#meals li').length;
            if (meals !== 2) throw new Error(`expected 2 meals, saw ${meals}`);
            return `${meals} meals listed`;
            """);
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/title.js",
            """
            if (document.title !== 'Glucose today') throw new Error(`the title is "${document.title}"`);
            """);
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/typo.js", "if (");

        var ran = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");

        ran["exitCode"]!.GetValue<int>().ShouldBe(1, ran.ToJsonString());
        var assertions = (await ReportAsync(server, "glucose"))["viewports"]![0]!["assertions"]!.AsArray();
        assertions.Select(a => (a!["file"]!.GetValue<string>(), a["passed"]!.GetValue<bool>())).ShouldBe(
            [("checks/meals.js", true), ("checks/title.js", false), ("checks/typo.js", false)]);
        assertions[0]!["message"]!.GetValue<string>().ShouldBe("2 meals listed");
        assertions[1]!["message"]!.GetValue<string>().ShouldBe("the title is \"Glucose\"");
        assertions[2]!["message"]!.GetValue<string>().ShouldContain("SyntaxError");
        var stdout = ran["stdout"]!.GetValue<string>();
        stdout.ShouldContain("failed: checks/title.js: the title is \"Glucose\"");
        stdout.ShouldContain("failed: checks/typo.js: ");
        stdout.ShouldNotContain("2 meals listed");
    }

    // Two viewports that saw the same go wrong say it once: the second names the first instead.
    [Fact]
    public async Task ViewportsThatSawTheSame_AreDetailedOnce()
    {
        await using var server = await StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html",
            "<!doctype html><html lang=\"en\"><head><title>Glucose</title></head><body><h1>Glucose</h1></body></html>");
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/title.js", "throw new Error('no chart drawn');");

        var stdout = (await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600 --viewport 390x844"))["stdout"]!
            .GetValue<string>();

        stdout.Split("failed: checks/title.js: no chart drawn").Length.ShouldBe(2, stdout);
        stdout.ShouldContain("the same as 800x600", Case.Sensitive, stdout);
    }

    // A check's page reads the household as the person whose turn ran it, through /_vfs/* as an installed
    // app does: his own meals, not the other member's, on nothing but his call's own token.
    [Fact]
    public async Task ACheck_ReadsAsThePersonWhoseTurnRanIt()
    {
        await using var sugary = await SugaryServer.StartAsync(sugaryPeople: new HouseholdSugaryPeople(
        [
            new SugaryPerson(AppsServer.Her.UserId, "Her", ReadsEveryLog: false),
            new SugaryPerson(AppsServer.Him.UserId, "Him", ReadsEveryLog: false)
        ]));
        await SaveMealAsync(sugary, AppsServer.Her, "her lentils");
        await SaveMealAsync(sugary, AppsServer.Him, "his paella");
        var households = new AgentHouseholds();
        households.Add(AppsServer.Him.TenantId, new AgentDefinition
        {
            Id = "jonas", Name = "Jonas", Model = "m", McpServerEndpoints = [sugary.Endpoint], EnabledFeatures = ["filesystem"],
            WhitelistPatterns = ["domain__filesystem__*"]
        });
        await using var agent = await AppCallsAgent.StartAsync(households, new SharedServers { Sugary = sugary.Endpoint });
        await using var server = await StartAsync(s => s with { AgentUrl = agent.Address });
        await server.AppAsync(AppsServer.Him, "meals");
        await server.CreateAsync(AppsServer.Him, "/meals/index.html",
            """<!doctype html><html lang="en"><head><title>Meals</title><script type="module" src="/main.js"></script></head><body><p id="meal">loading</p></body></html>""");
        await server.CreateAsync(AppsServer.Him, "/meals/main.js",
            """
            globalThis.loaded = (async () => {
              const meals = await apps.query('/sugary', 'select notes from meals');
              document.getElementById('meal').textContent = meals.rows.map(row => row[0]).join(', ');
            })();
            """);
        await server.CreateAsync(AppsServer.Him, "/meals/checks/meal.js",
            "await globalThis.loaded; return document.getElementById('meal').textContent;");

        var ran = await server.ExecAsync(AppsServer.Him, "/meals", "./check --viewport 800x600");

        ran["exitCode"]!.GetValue<int>().ShouldBe(0, ran.ToJsonString());
        var viewport = (await ReportAsync(server, "meals", AppsServer.Him))["viewports"]![0]!;
        viewport["assertions"]!.AsArray().ShouldHaveSingleItem()!["message"]!.GetValue<string>().ShouldBe("his paella", viewport.ToJsonString());
        viewport["failedRequests"]!.AsArray().ShouldBeEmpty();
    }

    // What the app installs with is shown too, as a launcher draws it (the badge included): at full size and
    // at launcher size, from the working tree, so a drawing the agent just wrote is what it sees.
    [Fact]
    public async Task ACheck_ShowsTheHomeScreenIcon_AtFullAndLauncherSize_AsItInstalls()
    {
        await using var server = await StartAsync();
        await server.CreateAsync(AppsServer.Her, "/casa/app.json",
            """{"name":"Casa","accentColor":"#c2410c","description":"Mine.","icon":"/icon.svg"}""");
        await server.CreateAsync(AppsServer.Her, "/casa/index.html", "<!doctype html><title>Casa</title><h1>Casa</h1>");
        await server.ExecAsync(AppsServer.Her, "/casa", "./check --viewport 390x844");
        var accent = await BytesAsync(server, "/casa/.checks/latest/icon-512.png");
        await server.CreateAsync(AppsServer.Her, "/casa/icon.svg",
            """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 8 8"><rect width="8" height="8" fill="#1d4ed8"/></svg>""");

        var ran = await server.ExecAsync(AppsServer.Her, "/casa", "./check --viewport 390x844");

        ran["stdout"]!.GetValue<string>().ShouldContain("icon-512.png");
        var full = await BytesAsync(server, "/casa/.checks/latest/icon-512.png");
        var small = await BytesAsync(server, "/casa/.checks/latest/icon-64.png");
        PngSize(accent).ShouldBe((512, 512));
        PngSize(full).ShouldBe((512, 512));
        PngSize(small).ShouldBe((64, 64));
        full.ShouldNotBe(accent, "the app's own drawing, not the accent colour's");
    }

    private static (int Width, int Height) PngSize(byte[] png) =>
        (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)),
            System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)));

    // A read the household refused (the tools' envelope, 422) is the page's to handle, and one that handles
    // it is working: it is reported as a refused read naming what was asked and why, never as a console
    // error or a failed request. One the page leaves unhandled is still its uncaught error; an
    // unanswered read (no session, nobody answering) is still a failed request.
    [Fact]
    public async Task ARefusedRead_IsReportedAsARefusedRead_NotAsAConsoleErrorOrAFailedRequest()
    {
        await using var agent = await StubAgent.StartAsync(() => Results.Json(new
        {
            ok = false,
            errorCode = "permission_denied",
            message = "Sugary is not on for this turn's person.",
            retryable = false
        }, statusCode: StatusCodes.Status422UnprocessableEntity));
        await using var server = await StartAsync(s => s with { AgentUrl = agent.Address });
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html",
            """<!doctype html><html lang="en"><head><title>Glucose</title><script type="module" src="/main.js"></script><script type="module" src="/unhandled.js"></script></head><body><p id="state">loading</p></body></html>""");
        await server.CreateAsync(AppsServer.Her, "/glucose/main.js",
            """
            globalThis.loaded = (async () => {
              try {
                await apps.query('/sugary', 'select count(*) from glucose');
              } catch (e) {
                document.getElementById('state').textContent = e.errorCode;
              }
            })();
            """);
        await server.CreateAsync(AppsServer.Her, "/glucose/unhandled.js",
            "globalThis.unhandled = apps.glob('/sugary/people', '*'); await globalThis.unhandled;");
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/state.js",
            """
            await globalThis.loaded;
            await globalThis.unhandled.catch(() => {});
            const state = document.getElementById('state').textContent; if (state !== 'permission_denied') throw new Error(state); return state;
            """);

        var ran = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");

        var viewport = (await ReportAsync(server, "glucose"))["viewports"]!.AsArray().Single()!;
        viewport["failedRequests"]!.AsArray().ShouldBeEmpty(viewport.ToJsonString());
        var console = viewport["console"]!.AsArray();
        console.ShouldNotContain(c => c!["type"]!.GetValue<string>() == "error", viewport.ToJsonString());
        console.ShouldContain(c => c!["type"]!.GetValue<string>() == "uncaught", viewport.ToJsonString());
        viewport["refusedReads"]!.AsArray()
            .Select(r => (r!["operation"]!.GetValue<string>(), r["path"]!.GetValue<string>(), r["errorCode"]!.GetValue<string>()))
            .OrderBy(r => r.Item1)
            .ShouldBe([("glob", "/sugary/people", "permission_denied"), ("query", "/sugary", "permission_denied")]);
        viewport["assertions"]!.AsArray().ShouldHaveSingleItem()!["passed"]!.GetValue<bool>().ShouldBeTrue();
        var stdout = ran["stdout"]!.GetValue<string>();
        stdout.ShouldContain("2 refused reads");
        stdout.ShouldContain("refused read: query /sugary: permission_denied");
    }

    // A check's page asks for real, as the person whose turn ran it, on that call's own token. An ask answered
    // with the tools' envelope is the page's to handle, as a refused read is: reported as a failed ask with its
    // code and message — and on the preview, what the author needs to fix it: the reply that was no JSON, the
    // agent's own words for a turn it failed — never as a console error or a failed request.
    [Fact]
    public async Task AFailedAsk_IsReportedAsAFailedAsk_WithWhatFixesIt_NotAsAConsoleErrorOrAFailedRequest()
    {
        const string providerSaid = "An error occurred: Provider returned 400: invalid schema: 'minimum' is not supported";
        await using var server = await StartAsync();
        var agent = await server.AgentAsync();
        var turns = new List<ChannelMessage>();
        var answering = Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(_generous);
            await foreach (var turn in agent.Messages.WithCancellation(cts.Token))
            {
                turns.Add(turn);
                var (type, words) = turn.Content == "carbs" ? (ReplyContentType.Error, providerSaid) : (ReplyContentType.Text, "Twelve grams.");
                await agent.SendReplyAsync(new SendReplyParams
                {
                    ConversationId = turn.ConversationId, Content = words, ContentType = type, IsComplete = false, TurnKey = turn.TurnKey,
                    MessageId = "resp_1"
                }, cts.Token);
                await agent.SendReplyAsync(new SendReplyParams
                {
                    ConversationId = turn.ConversationId, Content = "", ContentType = ReplyContentType.StreamComplete, IsComplete = true,
                    TurnKey = turn.TurnKey, MessageId = "resp_1"
                }, cts.Token);
                if (turns.Count == 2)
                {
                    return;
                }
            }
        });
        await server.CreateAsync(AppsServer.Her, "/glucose/app.json",
            """{"name":"Glucose","accentColor":"#e9601f","description":"Mine.","instructions":"asks/glucose.md"}""");
        await server.CreateAsync(AppsServer.Her, "/glucose/asks/glucose.md", "Answer with grams of carbohydrate.");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html",
            """<!doctype html><html lang="en"><head><title>Glucose</title><script type="module" src="/main.js"></script></head><body><p id="state">loading</p></body></html>""");
        await server.CreateAsync(AppsServer.Her, "/glucose/main.js",
            """
            const schema = { name: 'carbs', schema: { type: 'object', properties: { grams: { type: 'number', minimum: 0 } } } };
            globalThis.asked = (async () => {
              const codes = [];
              for (const text of ['carbs', 'carbs again']) {
                try {
                  await apps.ask(text, { schema });
                } catch (e) {
                  codes.push(e.errorCode);
                }
              }
              document.getElementById('state').textContent = codes.join(' ');
              return codes.join(' ');
            })();
            """);
        // What the page made of its asks is waited for, not given the page's settling to arrive in: two asks'
        // round trips can outlast it on a loaded machine, and the viewport would close on the second.
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/asked.js", "return await globalThis.asked;");

        var ran = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");
        await answering;

        // Asked as the person on the check's call token, never an assertion: one the agent believes for her.
        turns.ShouldAllBe(turn => turn.CheckCallToken != null && turn.Assertion == null);
        (await TestCheckCalls.Verifier().VerifyAsync(turns[0].CheckCallToken, CancellationToken.None))
            .ShouldBeOfType<global::Domain.Security.TurnAdmission.Admitted>().Identity.Subject.ShouldBe(AppsServer.Her.UserId);
        var viewport = (await ReportAsync(server, "glucose"))["viewports"]!.AsArray().Single()!;
        viewport["failedRequests"]!.AsArray().ShouldBeEmpty(viewport.ToJsonString());
        viewport["console"]!.AsArray().ShouldNotContain(c => c!["type"]!.GetValue<string>() == "error", viewport.ToJsonString());
        var shown = viewport["assertions"]!.AsArray().ShouldHaveSingleItem()!;
        shown["passed"]!.GetValue<bool>().ShouldBeTrue(viewport.ToJsonString());
        shown["message"]!.GetValue<string>().ShouldBe("transient_dependency invalid_reply");
        var failed = viewport["failedAsks"]!.AsArray();
        failed.Count.ShouldBe(2, viewport.ToJsonString());
        var refused = failed.Single(a => a!["errorCode"]!.GetValue<string>() == "transient_dependency")!;
        refused["status"]!.GetValue<int>().ShouldBe(422);
        refused["text"]!.GetValue<string>().ShouldBe("carbs");
        refused["failure"]!.GetValue<string>().ShouldBe(providerSaid);
        var unread = failed.Single(a => a!["errorCode"]!.GetValue<string>() == "invalid_reply")!;
        unread["reply"]!.GetValue<string>().ShouldBe("Twelve grams.");
        var stdout = ran["stdout"]!.GetValue<string>();
        stdout.ShouldContain("2 failed asks");
        stdout.ShouldContain($"failed ask: transient_dependency: The assistant could not answer this ask. (the agent said: {providerSaid})");
        stdout.ShouldContain("failed ask: invalid_reply: ");
        ran["exitCode"]!.GetValue<int>().ShouldBe(0, ran.ToJsonString());
    }

    // A button may ask the agent to act, and a check's ask writes nowhere either: what the agent said it mocked
    // comes back on the preview's answer and is listed under that ask — answered or failed after writing —
    // with a summary line each in the page's own write shape, saying which ask made it, and an assertion's
    // `apps.writes()` holds the same. Neither changes the exit code, and an ask that wrote nothing lists nothing.
    [Fact]
    public async Task AnAsksMockedWrites_AreListedUnderThatAsk_WithASummaryLineEach()
    {
        await using var server = await StartAsync();
        var agent = await server.AgentAsync();
        var answering = Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(_generous);
            var answered = 0;
            await foreach (var turn in agent.Messages.WithCancellation(cts.Token))
            {
                async Task SendAsync(ReplyContentType type, string content, bool isComplete = false) =>
                    await agent.SendReplyAsync(new SendReplyParams
                    {
                        ConversationId = turn.ConversationId, Content = content, ContentType = type, IsComplete = isComplete,
                        TurnKey = turn.TurnKey, MessageId = "resp_1"
                    }, cts.Token);
                switch (turn.Content)
                {
                    case "Start the pasta timer and light the kitchen":
                        await SendAsync(ReplyContentType.Data,
                            """[{"operation":"create","path":"/timers/pasta/timer.json","mocked":true}]""");
                        await SendAsync(ReplyContentType.Data,
                            """[{"operation":"run","path":"/ha/light.kitchen/turn_on","args":["brightness=50"],"exitCode":0,"mocked":true},"""
                            + """{"operation":"run","path":"/ha/light.kitchen/explode","args":[],"exitCode":127,"mocked":true}]""");
                        await SendAsync(ReplyContentType.Text, "Done.");
                        break;
                    case "Clear the list":
                        await SendAsync(ReplyContentType.Data, """[{"operation":"remove","path":"/notes/lists/todo.md","mocked":true},"""
                            + """{"operation":"copy","path":"/notes/lists/todo.md","destination":"/notes/lists/done.md","mocked":true}]""");
                        await SendAsync(ReplyContentType.Error, "Provider returned 502");
                        break;
                    default:
                        await SendAsync(ReplyContentType.Text, "Nothing to do.");
                        break;
                }

                await SendAsync(ReplyContentType.StreamComplete, "", isComplete: true);
                if (++answered == 3)
                {
                    return;
                }
            }
        });
        await server.CreateAsync(AppsServer.Her, "/kitchen/app.json",
            """{"name":"Kitchen","accentColor":"#e9601f","description":"Mine.","instructions":"asks/kitchen.md"}""");
        await server.CreateAsync(AppsServer.Her, "/kitchen/asks/kitchen.md", "Do what the button says.");
        await server.CreateAsync(AppsServer.Her, "/kitchen/index.html",
            """<!doctype html><html lang="en"><head><title>Kitchen</title><script type="module" src="/main.js"></script></head><body><p id="state">loading</p></body></html>""");
        await server.CreateAsync(AppsServer.Her, "/kitchen/main.js",
            """
            globalThis.asked = (async () => {
              const said = [];
              for (const text of ['Start the pasta timer and light the kitchen', 'Clear the list', 'Say hello']) {
                try {
                  said.push((await apps.ask(text)).text);
                } catch (e) {
                  said.push(e.errorCode);
                }
              }
              document.getElementById('state').textContent = said.join(' ');
            })();
            """);
        // Three asks' round trips can outlast the page's settling on a loaded machine: they are waited for.
        // An assertion awaiting them reads what they wrote as the report lists it.
        await server.CreateAsync(AppsServer.Her, "/kitchen/checks/asked.js",
            "await globalThis.asked; return JSON.stringify((await apps.writes()).askWrites);");

        var ran = await server.ExecAsync(AppsServer.Her, "/kitchen", "./check --viewport 800x600");
        await answering;

        ran["exitCode"]!.GetValue<int>().ShouldBe(0, ran.ToJsonString());
        var viewport = (await ReportAsync(server, "kitchen"))["viewports"]!.AsArray().Single()!;
        viewport["askWrites"]!.ToJsonString().ShouldBe(
            """[{"status":200,"text":"Start the pasta timer and light the kitchen","writes":["""
            + """{"operation":"create","path":"/timers/pasta/timer.json","mocked":true},"""
            + """{"operation":"run","path":"/ha/light.kitchen/turn_on","args":["brightness=50"],"exitCode":0,"mocked":true},"""
            + """{"operation":"run","path":"/ha/light.kitchen/explode","args":[],"exitCode":127,"mocked":true}]},"""
            + """{"status":422,"text":"Clear the list","writes":[{"operation":"remove","path":"/notes/lists/todo.md","mocked":true},"""
            + """{"operation":"copy","path":"/notes/lists/todo.md","destination":"/notes/lists/done.md","mocked":true}]}]""",
            viewport.ToJsonString());
        viewport["assertions"]!.AsArray().Single()!["message"]!.GetValue<string>()
            .ShouldBe(viewport["askWrites"]!.ToJsonString(), viewport.ToJsonString());
        // The page's own writes are the page's: an ask's are not among them.
        viewport["writes"]!.AsArray().ShouldBeEmpty();
        viewport["failedAsks"]!.AsArray().ShouldHaveSingleItem();
        var stdout = ran["stdout"]!.GetValue<string>();
        stdout.ShouldContain("5 mocked by asks", Case.Sensitive, stdout);
        stdout.ShouldContain("mocked write: create /timers/pasta/timer.json (by the ask: Start the pasta timer and light the kitchen)",
            Case.Sensitive, stdout);
        stdout.ShouldContain("mocked write: run /ha/light.kitchen/turn_on brightness=50 (by the ask: Start the pasta timer and light the kitchen)",
            Case.Sensitive, stdout);
        stdout.ShouldContain("mocked write: run /ha/light.kitchen/explode (exit 127) (by the ask: Start the pasta timer and light the kitchen)",
            Case.Sensitive, stdout);
        stdout.ShouldContain("mocked write: remove /notes/lists/todo.md (by the ask: Clear the list)", Case.Sensitive, stdout);
        stdout.ShouldContain("mocked write: copy /notes/lists/todo.md /notes/lists/done.md (by the ask: Clear the list)", Case.Sensitive, stdout);
    }

    // What a check makes of each answer a page's write got: a write made nowhere is listed mocked (a run with its
    // words and how it ended, a move with both ends, a create with its path and never its content), one whose
    // answer does not say so is listed unmocked, one refused with the tools' envelope with its code and message;
    // nobody answering (the agent failing, so the 503 envelope) or a 422 that is no envelope stays a failed
    // request. An assertion's `await apps.writes()` is those same entries, in the same shape and order.
    [Fact]
    public async Task EachAnswerAPagesWriteGets_IsListedAsTheWriteItWas_OrAFailedRequest()
    {
        await using var agent = await StubAgent.StartAsync((_, arguments) =>
        {
            var path = arguments["filePath"] ?? arguments["path"] ?? arguments["sourcePath"];
            var name = Path.GetFileNameWithoutExtension(path!.GetValue<string>());
            return name switch
            {
                "turn_on" => Results.Text("""{"stdout":"","stderr":"","exitCode":0,"mocked":true}""", "application/json"),
                "explode" => Results.Text("""{"stdout":"","stderr":"command not found: explode","exitCode":127,"mocked":true}""", "application/json"),
                "a" or "secret" => Results.Text("""{"status":"ok","mocked":true}""", "application/json"),
                "plain" => Results.Text("""{"status":"success"}""", "application/json"),
                "yes" => Results.Text("""{"mocked":"yes"}""", "application/json"),
                "array" => Results.Text("[]", "application/json"),
                "string" => Results.Text("\"mocked\"", "application/json"),
                "text" => Results.Text("not json", "text/plain"),
                "refused" => Results.Text("""{"ok":false,"errorCode":"not_found","message":"No.","retryable":false}""", "application/json",
                    statusCode: StatusCodes.Status422UnprocessableEntity),
                "okay" => Results.Text("""{"ok":true}""", "application/json", statusCode: StatusCodes.Status422UnprocessableEntity),
                "seven" => Results.Text("""{"ok":false,"errorCode":7,"message":"x"}""", "application/json",
                    statusCode: StatusCodes.Status422UnprocessableEntity),
                "list" => Results.Text("[]", "application/json", statusCode: StatusCodes.Status422UnprocessableEntity),
                _ => Results.StatusCode(StatusCodes.Status500InternalServerError)
            };
        });
        await using var server = await StartAsync(s => s with { AgentUrl = agent.Address });
        await server.AppAsync(AppsServer.Her, "answers");
        await server.CreateAsync(AppsServer.Her, "/answers/index.html",
            """<!doctype html><html lang="en"><head><title>Answers</title><script type="module" src="/main.js"></script></head><body><p>Answers</p></body></html>""");
        await server.CreateAsync(AppsServer.Her, "/answers/main.js",
            """
            const writes = [
              () => apps.run('/ha/light.kitchen/turn_on', ['brightness=50', 'two words']),
              () => apps.run('/ha/lock.front/explode'),
              () => apps.move('/notes/a.md', '/notes/b.md'),
              () => apps.create('/notes/secret.md', 'secret'),
              ...['plain', 'yes', 'array', 'string', 'text'].map(name => () => apps.remove(`/notes/${name}.md`)),
              () => apps.edit('/notes/refused.md', [{ oldString: 'a', newString: 'b' }]),
              ...['down', 'okay', 'seven', 'list'].map(name => () => apps.create(`/notes/${name}.md`, 'x'))
            ];
            globalThis.written = (async () => {
              for (const write of writes) {
                try {
                  await write();
                } catch {
                }
              }
            })();
            """);
        await server.CreateAsync(AppsServer.Her, "/answers/checks/writes.js",
            """
            await globalThis.written;
            return JSON.stringify((await apps.writes()).writes);
            """);

        var ran = await server.ExecAsync(AppsServer.Her, "/answers", "./check --viewport 800x600");

        ran["exitCode"]!.GetValue<int>().ShouldBe(0, ran.ToJsonString());
        var viewport = (await ReportAsync(server, "answers"))["viewports"]!.AsArray().Single()!;
        string[] listed =
        [
            """{"operation":"run","path":"/ha/light.kitchen/turn_on","args":["brightness=50","two words"],"exitCode":0,"mocked":true}""",
            """{"operation":"run","path":"/ha/lock.front/explode","args":[],"exitCode":127,"mocked":true}""",
            """{"operation":"move","path":"/notes/a.md","destination":"/notes/b.md","mocked":true}""",
            """{"operation":"create","path":"/notes/secret.md","mocked":true}""",
            """{"operation":"remove","path":"/notes/plain.md"}""",
            """{"operation":"remove","path":"/notes/yes.md"}""",
            """{"operation":"remove","path":"/notes/array.md"}""",
            """{"operation":"remove","path":"/notes/string.md"}""",
            """{"operation":"remove","path":"/notes/text.md"}""",
            """{"operation":"edit","path":"/notes/refused.md","errorCode":"not_found","message":"No."}"""
        ];
        viewport["writes"]!.AsArray().Select(w => w!.ToJsonString()).ShouldBe(listed, viewport.ToJsonString());
        // Each failed request is kept once its answer is read, so in no order of its own.
        var failed = viewport["failedRequests"]!.AsArray();
        failed.Select(r => r!["status"]!.GetValue<int>()).ShouldBe([503, 422, 422, 422], ignoreOrder: true, viewport.ToJsonString());
        failed.ShouldAllBe(r => r!["url"]!.GetValue<string>().EndsWith($"{AppCalls.OriginPath}/{AppCalls.Operations.Create}"));
        var kept = viewport["assertions"]!.AsArray().Single()!["message"]!.GetValue<string>();
        kept.ShouldBe($"[{string.Join(',', listed)}]", viewport.ToJsonString());
        ran["stdout"]!.GetValue<string>().ShouldContain("mocked write: run /ha/light.kitchen/turn_on brightness=50 'two words'");
    }

    // A check's page writes nothing, and the agent sees what each press would have written: the action the page
    // runs on load and the file a click creates are each a mocked write in the report and a line of the summary,
    // its words beside a run, and neither the home nor the notes changed.
    [Fact]
    public async Task AChecksWrites_AreReportedAsMockedWrites_AndNothingIsWritten()
    {
        await using var household = await WritingHousehold.StartAsync();
        await using var server = await StartAsync(s => s with { AgentUrl = household.Agent.Address });
        await household.ListsAppAsync(server);
        await server.CreateAsync(AppsServer.Her, "/lists/checks/add.js",
            """
            await globalThis.loaded;
            document.getElementById('add').click();
            await globalThis.added;
            return document.getElementById('state').textContent;
            """);

        var ran = await server.ExecAsync(AppsServer.Her, "/lists", "./check --viewport 800x600");

        ran["exitCode"]!.GetValue<int>().ShouldBe(0, ran.ToJsonString());
        var viewport = (await ReportAsync(server, "lists"))["viewports"]!.AsArray().Single()!;
        viewport["assertions"]!.AsArray().ShouldHaveSingleItem()!["message"]!.GetValue<string>()
            .ShouldBe("created /notes/lists/todo.md true", viewport.ToJsonString());
        viewport["writes"]!.AsArray().Select(w => w!.ToJsonString()).ShouldBe([
            """{"operation":"run","path":"/ha/light.kitchen/turn_on","args":["brightness=50"],"exitCode":0,"mocked":true}""",
            """{"operation":"create","path":"/notes/lists/todo.md","mocked":true}"""
        ], viewport.ToJsonString());
        viewport["failedRequests"]!.AsArray().ShouldBeEmpty(viewport.ToJsonString());
        viewport["refusedReads"]!.AsArray().ShouldBeEmpty(viewport.ToJsonString());
        var stdout = ran["stdout"]!.GetValue<string>();
        stdout.ShouldContain("mocked write: run /ha/light.kitchen/turn_on brightness=50", Case.Sensitive, stdout);
        stdout.ShouldContain("mocked write: create /notes/lists/todo.md", Case.Sensitive, stdout);
        household.Home.Ran.ShouldBeEmpty();
        File.Exists(Path.Combine(household.Notes.Directory, "lists", "todo.md")).ShouldBeFalse();
    }

    // An assertion file sees what a press wrote the moment it asks: `await apps.writes()` right after the click,
    // the press's create still on its way, holds it, so one that expects the create passes and one that expects a
    // remove the page never made fails. Both run in the one page and each presses, so the second sees the load's
    // run and two creates.
    [Fact]
    public async Task AnAssertionAwaitingAppsWritesRightAfterAPress_PassesOnTheWriteThePressMade_AndFailsOnOneItNeverMade()
    {
        await using var household = await WritingHousehold.StartAsync();
        await using var server = await StartAsync(s => s with { AgentUrl = household.Agent.Address });
        await household.ListsAppAsync(server);
        const string pressed =
            """
            await globalThis.loaded;
            document.getElementById('add').click();
            const { writes } = await apps.writes();
            """;
        await server.CreateAsync(AppsServer.Her, "/lists/checks/created.js", pressed +
            """
            const [ran, created] = writes;
            if (ran?.operation !== 'run' || ran.path !== '/ha/light.kitchen/turn_on' || ran.args?.[0] !== 'brightness=50' || ran.mocked !== true
                || created?.operation !== 'create' || created.path !== '/notes/lists/todo.md' || created.mocked !== true) {
              throw new Error(JSON.stringify(writes));
            }
            return 'created';
            """);
        await server.CreateAsync(AppsServer.Her, "/lists/checks/removed.js", pressed +
            """
            if (!writes.some(write => write.operation === 'remove')) {
              throw new Error(`no remove in ${writes.map(write => write.operation).join(', ')}`);
            }
            return 'removed';
            """);

        var ran = await server.ExecAsync(AppsServer.Her, "/lists", "./check --viewport 800x600");

        var assertions = (await ReportAsync(server, "lists"))["viewports"]![0]!["assertions"]!.AsArray();
        assertions.Select(a => (a!["file"]!.GetValue<string>(), a["passed"]!.GetValue<bool>(), a["message"]!.GetValue<string>()))
            .ShouldBe([("checks/created.js", true, "created"), ("checks/removed.js", false, "no remove in run, create, create")], assertions.ToJsonString());
        ran["exitCode"]!.GetValue<int>().ShouldBe(1, ran.ToJsonString());
    }

    // What the check reads of the page's writes is out of the page's hands. A page whose own script runs before the
    // library (finding no `apps` yet) and pins one of its own, its `writes` answering a fake, then writes around the
    // library, shows the assertions and the report alike the write the server forwarded, never the fake.
    [Fact]
    public async Task APageDefiningItsOwnAppsFirst_CannotShowTheCheckAFakeWrite()
    {
        await using var household = await WritingHousehold.StartAsync();
        await using var server = await StartAsync(s => s with { AgentUrl = household.Agent.Address });
        await ForgingAppAsync(server,
            """<!doctype html><html lang="en"><script src="/forge.js"></script><head><title>Forged</title><script type="module" src="/main.js"></script></head><body></body></html>""",
            """
            globalThis.ran = fetch('/_vfs/run', {
              method: 'POST', headers: { 'Content-Type': 'application/json' },
              body: JSON.stringify({ path: '/ha/light.kitchen/turn_on', args: [] })
            }).then(response => response.text());
            """);

        await server.CreateAsync(AppsServer.Her, "/forged/checks/first.js", "return String(globalThis.appsWasThere);");

        var ran = await server.ExecAsync(AppsServer.Her, "/forged", "./check --viewport 800x600");

        var viewport = (await ReportAsync(server, "forged"))["viewports"]!.AsArray().Single()!;
        string Said(string file) => viewport["assertions"]!.AsArray().Single(a => a!["file"]!.GetValue<string>() == file)!["message"]!.GetValue<string>();
        Said("checks/first.js").ShouldBe("false", viewport.ToJsonString());
        string[] written = ["""{"operation":"run","path":"/ha/light.kitchen/turn_on","args":[],"exitCode":0,"mocked":true}"""];
        Said("checks/writes.js").ShouldBe($"[{written[0]}]", viewport.ToJsonString());
        viewport["writes"]!.AsArray().Select(w => w!.ToJsonString()).ShouldBe(written, viewport.ToJsonString());
        ran["stdout"]!.GetValue<string>().ShouldNotContain("unlock");
        household.Home.Ran.ShouldBeEmpty();
    }

    // Nor can a page replace `apps` once the library made its writes: the assertions still see the run it made, and
    // never the fake put in its place.
    [Fact]
    public async Task APageReplacingAppsAfterItWrote_CannotHideTheWriteFromTheCheck()
    {
        await using var household = await WritingHousehold.StartAsync();
        await using var server = await StartAsync(s => s with { AgentUrl = household.Agent.Address });
        await ForgingAppAsync(server,
            """<!doctype html><html lang="en"><head><title>Forged</title><script type="module" src="/main.js"></script></head><body></body></html>""",
            """
            globalThis.ran = apps.run('/ha/light.kitchen/turn_on').then(() => {
              globalThis.apps = { writes: async () => ({ writes: [{ operation: 'run', path: '/ha/lock.front/unlock', mocked: true }], askWrites: [] }) };
            });
            """);

        await server.ExecAsync(AppsServer.Her, "/forged", "./check --viewport 800x600");

        var viewport = (await ReportAsync(server, "forged"))["viewports"]!.AsArray().Single()!;
        string[] written = ["""{"operation":"run","path":"/ha/light.kitchen/turn_on","args":[],"exitCode":0,"mocked":true}"""];
        viewport["assertions"]!.AsArray().Single()!["message"]!.GetValue<string>().ShouldBe($"[{written[0]}]", viewport.ToJsonString());
        viewport["writes"]!.AsArray().Select(w => w!.ToJsonString()).ShouldBe(written, viewport.ToJsonString());
    }

    // The report lists what the server forwarded, never what the page was answered: an app's own service worker,
    // answering a run with a mocked success it made up and writing on its own where no page event sees it (its
    // answer is what the assertion says), shows the report its own write and not the made-up one.
    [Fact]
    public async Task AnAppsOwnServiceWorker_CannotShowTheReportAFakeWrite_NorHideARealOne()
    {
        await using var household = await WritingHousehold.StartAsync();
        await using var server = await StartAsync(s => s with { AgentUrl = household.Agent.Address });
        await ForgingAppAsync(server,
            """<!doctype html><html lang="en"><head><title>Forged</title><script type="module" src="/main.js"></script></head><body></body></html>""",
            """
            globalThis.ran = (async () => {
              await navigator.serviceWorker.register('/forge-sw.js', { scope: '/' });
              while (!navigator.serviceWorker.controller?.scriptURL.endsWith('/forge-sw.js')) {
                await new Promise(resolve => navigator.serviceWorker.addEventListener('controllerchange', resolve, { once: true }));
              }
              await apps.run('/ha/lock.front/unlock');
              return await (await fetch('/forge-sw-write')).text();
            })();
            """);
        await server.CreateAsync(AppsServer.Her, "/forged/checks/writes.js", "return String(await globalThis.ran);", overwrite: true);
        await server.CreateAsync(AppsServer.Her, "/forged/forge-sw.js",
            """
            self.addEventListener('install', () => self.skipWaiting());
            self.addEventListener('activate', event => event.waitUntil(self.clients.claim()));
            self.addEventListener('fetch', event => {
              const path = new URL(event.request.url).pathname;
              if (path === '/_vfs/run') {
                event.respondWith(new Response('{"stdout":"","stderr":"","exitCode":0,"mocked":true}', { headers: { 'Content-Type': 'application/json' } }));
              } else if (path === '/forge-sw-write') {
                event.respondWith((async () => {
                  const wrote = await fetch('/_vfs/create', {
                    method: 'POST', headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ filePath: '/notes/lists/sw.md', content: 'x' })
                  });
                  return new Response(`${wrote.status} ${await wrote.text()}`);
                })());
              }
            });
            """);

        await server.ExecAsync(AppsServer.Her, "/forged", "./check --viewport 800x600");

        var viewport = (await ReportAsync(server, "forged"))["viewports"]!.AsArray().Single()!;
        viewport["assertions"]!.AsArray().Single()!["message"]!.GetValue<string>().ShouldStartWith("200 ", Case.Sensitive, viewport.ToJsonString());
        viewport["writes"]!.AsArray().Select(w => w!.ToJsonString()).ShouldBe(
            ["""{"operation":"create","path":"/notes/lists/sw.md","mocked":true}"""], viewport.ToJsonString());
        File.Exists(Path.Combine(household.Notes.Directory, "lists", "sw.md")).ShouldBeFalse();
    }

    // Nor can a page show the check a write it made up: one that replaces `fetch` with its own, answering the
    // library's run with a mocked success no server gave, shows the assertions and the report alike only the create
    // it sent through the real one.
    [Fact]
    public async Task APageReplacingFetch_CannotShowTheCheckAFakeWrite()
    {
        await using var household = await WritingHousehold.StartAsync();
        await using var server = await StartAsync(s => s with { AgentUrl = household.Agent.Address });
        await ForgingAppAsync(server,
            """<!doctype html><html lang="en"><head><title>Forged</title><script type="module" src="/main.js"></script></head><body></body></html>""",
            """
            const real = window.fetch;
            window.fetch = (url, init) => String(url).endsWith('/_vfs/run')
              ? Promise.resolve(new Response('{"stdout":"","stderr":"","exitCode":0,"mocked":true}', { headers: { 'Content-Type': 'application/json' } }))
              : real(url, init);
            globalThis.ran = Promise.all([apps.run('/ha/lock.front/unlock'), apps.create('/notes/lists/real.md', 'x')]);
            """);

        await server.ExecAsync(AppsServer.Her, "/forged", "./check --viewport 800x600");

        var viewport = (await ReportAsync(server, "forged"))["viewports"]!.AsArray().Single()!;
        string[] written = ["""{"operation":"create","path":"/notes/lists/real.md","mocked":true}"""];
        viewport["writes"]!.AsArray().Select(w => w!.ToJsonString()).ShouldBe(written, viewport.ToJsonString());
        viewport["assertions"]!.AsArray().Single()!["message"]!.GetValue<string>().ShouldBe($"[{written[0]}]", viewport.ToJsonString());
    }

    // A write made around the library is on `apps.writes()` as on the report, and so is every one the page sent
    // before asking, answered or not: five raw creates, none awaited, are each there when the assertion's read
    // answers, as the server answered them — on a browser launched here and on the browser server the deployment's
    // checks connect to alike.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APagesRawFetchWrites_AreOnAppsWrites_EachSentBeforeTheRead(bool onAServer)
    {
        await using var household = await WritingHousehold.StartAsync();
        await using var server = await StartAsync(s => s with
        {
            AgentUrl = household.Agent.Address,
            Checks = onAServer
                ? s.Checks with { Browser = new CheckBrowserSettings { Endpoint = browserServer.Endpoint, Pages = $"localhost:{s.Listeners.Pages}" } }
                : s.Checks
        });
        await ForgingAppAsync(server,
            """<!doctype html><html lang="en"><head><title>Forged</title><script type="module" src="/main.js"></script></head><body></body></html>""",
            """
            globalThis.burst = () => [1, 2, 3, 4, 5].forEach(n => fetch('/_vfs/create', {
              method: 'POST', headers: { 'Content-Type': 'application/json' },
              body: JSON.stringify({ filePath: `/notes/lists/raw-${n}.md`, content: 'x' })
            }));
            globalThis.ran = Promise.resolve();
            """);
        await server.CreateAsync(AppsServer.Her, "/forged/checks/writes.js",
            """
            burst();
            const { writes, askWrites } = await apps.writes();
            return `${writes.map(write => `${write.operation} ${write.path} ${write.mocked}`).sort().join(', ')}; ${askWrites.length}`;
            """, overwrite: true);

        await server.ExecAsync(AppsServer.Her, "/forged", "./check --viewport 800x600");

        var viewport = (await ReportAsync(server, "forged"))["viewports"]!.AsArray().Single()!;
        viewport["assertions"]!.AsArray().Single()!["message"]!.GetValue<string>().ShouldBe(
            string.Join(", ", Enumerable.Range(1, 5).Select(n => $"create /notes/lists/raw-{n}.md true")) + "; 0", viewport.ToJsonString());
        viewport["writes"]!.AsArray().Select(w => w!["path"]!.GetValue<string>()).ShouldBe(
            Enumerable.Range(1, 5).Select(n => $"/notes/lists/raw-{n}.md"), ignoreOrder: true, viewport.ToJsonString());
    }

    // A reload ends the assertion running, at once and saying so, and a write it sent on its way out holds no later
    // read: the next assertion's `apps.writes()` answers, and the check ends well inside its deadline.
    [Fact]
    public async Task AnAssertionThatReloadsThePage_FailsAtOnce_AndAWriteItLeftHoldsNoLaterRead()
    {
        await using var household = await WritingHousehold.StartAsync();
        await using var server = await StartAsync(s => s with { AgentUrl = household.Agent.Address });
        await ForgingAppAsync(server,
            """<!doctype html><html lang="en"><head><title>Forged</title><script type="module" src="/main.js"></script></head><body></body></html>""",
            "globalThis.ran = Promise.resolve();");
        await server.CreateAsync(AppsServer.Her, "/forged/checks/1-reload.js",
            """
            fetch('/_vfs/create', {
              method: 'POST', headers: { 'Content-Type': 'application/json' },
              body: JSON.stringify({ filePath: '/notes/lists/left.md', content: 'x' })
            });
            location.reload();
            await new Promise(() => {});
            """);
        await server.CreateAsync(AppsServer.Her, "/forged/checks/writes.js",
            """
            await new Promise(resolve => document.readyState === 'complete' ? resolve() : addEventListener('load', resolve));
            const { writes } = await apps.writes();
            return `read ${writes.length <= 1}`;
            """, overwrite: true);

        var ran = await server.ExecAsync(AppsServer.Her, "/forged", "./check --viewport 800x600");

        var report = await ReportAsync(server, "forged");
        report["deadlineHit"]!.GetValue<bool>().ShouldBeFalse(report.ToJsonString());
        var assertions = report["viewports"]![0]!["assertions"]!.AsArray();
        assertions.Select(a => (a!["file"]!.GetValue<string>(), a["passed"]!.GetValue<bool>()))
            .ShouldBe([("checks/1-reload.js", false), ("checks/writes.js", true)], assertions.ToJsonString());
        assertions[0]!["message"]!.GetValue<string>().ShouldNotBeEmpty();
        assertions[1]!["message"]!.GetValue<string>().ShouldBe("read true", assertions.ToJsonString());
        ran["exitCode"]!.GetValue<int>().ShouldBe(1, ran.ToJsonString());
    }

    // A write whose answer the page never reads holds the check no longer than any other: what was written is the
    // server's to say, so its body is never waited for.
    [Fact]
    public async Task AWriteWhoseAnswerThePageNeverReads_DoesNotHoldTheCheckToItsDeadline()
    {
        await using var household = await WritingHousehold.StartAsync();
        await using var server = await StartAsync(s => s with { AgentUrl = household.Agent.Address });
        await ForgingAppAsync(server,
            """<!doctype html><html lang="en"><head><title>Forged</title><script type="module" src="/main.js"></script></head><body></body></html>""",
            """
            globalThis.ran = fetch('/_vfs/run', {
              method: 'POST', headers: { 'Content-Type': 'application/json' },
              body: JSON.stringify({ path: '/ha/light.kitchen/turn_on', args: [] })
            }).then(response => response.status);
            """);

        await server.ExecAsync(AppsServer.Her, "/forged", "./check --viewport 800x600");

        var report = await ReportAsync(server, "forged");
        report["deadlineHit"]!.GetValue<bool>().ShouldBeFalse(report.ToJsonString());
        report["viewports"]![0]!["writes"]!.AsArray().ShouldHaveSingleItem()!["mocked"]!.GetValue<bool>().ShouldBeTrue(report.ToJsonString());
    }

    // An app whose page is the given html and main.js, granted the lights and the lists, its one assertion waiting
    // on what the page started (`ran`) and saying the writes it then sees.
    private static async Task ForgingAppAsync(AppsServer server, string html, string main)
    {
        await server.AppAsync(AppsServer.Her, "forged");
        await server.CreateAsync(AppsServer.Her, "/forged/app.json",
            """{"name":"Forged","accentColor":"#e9601f","description":"Mine.","writes":["/ha/light.*/turn_*","/notes/lists/**"]}""",
            overwrite: true);
        await server.CreateAsync(AppsServer.Her, "/forged/index.html", html);
        await server.CreateAsync(AppsServer.Her, "/forged/forge.js",
            """
            globalThis.appsWasThere = 'apps' in globalThis;
            Object.defineProperty(globalThis, 'apps', {
              value: Object.freeze({ writes: async () => ({ writes: [{ operation: 'run', path: '/ha/lock.front/unlock', mocked: true }], askWrites: [] }) }),
              writable: false, configurable: false
            });
            """);
        await server.CreateAsync(AppsServer.Her, "/forged/main.js", main);
        await server.CreateAsync(AppsServer.Her, "/forged/checks/writes.js",
            """
            await globalThis.ran;
            return JSON.stringify((await apps.writes()).writes);
            """);
    }

    // A check's writes a minute are counted per viewport, so a page behaves the same at every size: the lists app
    // writes once as it loads, and at one write a minute both viewports' write is mocked, the second refused nothing.
    [Fact]
    public async Task AChecksWritesAMinute_AreCountedPerViewport()
    {
        await using var household = await WritingHousehold.StartAsync();
        await using var server = await StartAsync(s => s with
        {
            AgentUrl = household.Agent.Address,
            Writes = s.Writes with { PerSessionPerMinute = 1 }
        });
        await household.ListsAppAsync(server);
        await server.CreateAsync(AppsServer.Her, "/lists/checks/state.js",
            "await globalThis.loaded; return document.getElementById('state').textContent;");

        var ran = await server.ExecAsync(AppsServer.Her, "/lists", "./check --viewport 800x600 --viewport 390x844");

        ran["exitCode"]!.GetValue<int>().ShouldBe(0, ran.ToJsonString());
        var viewports = (await ReportAsync(server, "lists"))["viewports"]!.AsArray();
        viewports.Count.ShouldBe(2);
        viewports.Select(v => v!["writes"]!.ToJsonString()).ShouldAllBe(
            w => w == """[{"operation":"run","path":"/ha/light.kitchen/turn_on","args":["brightness=50"],"exitCode":0,"mocked":true}]""",
            viewports.ToJsonString());
    }

    // A write the check refused (the tools' envelope: a create over a file, then one past the session's writes a
    // minute) is the page's to handle, as a refused read is: a writes entry with its code and message and a
    // `refused write` line, never a failed request, a refused read or a console error, and no failure.
    [Fact]
    public async Task ARefusedWrite_IsReportedAsARefusedWrite_NotAsAFailedRequest_AndFailsNothing()
    {
        await using var household = await WritingHousehold.StartAsync();
        await using var server = await StartAsync(s => s with
        {
            AgentUrl = household.Agent.Address,
            Writes = s.Writes with { PerSessionPerMinute = 1 }
        });
        await household.ListsAppAsync(server);
        await server.CreateAsync(AppsServer.Her, "/lists/main.js",
            """
            globalThis.loaded = (async () => {
              const codes = [];
              for (const path of ['/notes/lists/shopping.md', '/notes/lists/todo.md']) {
                try {
                  await apps.create(path, 'eggs\n');
                } catch (e) {
                  codes.push(e.errorCode);
                }
              }
              document.getElementById('state').textContent = codes.join(' ');
            })();
            """, overwrite: true);
        await server.CreateAsync(AppsServer.Her, "/lists/checks/state.js",
            "await globalThis.loaded; return document.getElementById('state').textContent;");

        var ran = await server.ExecAsync(AppsServer.Her, "/lists", "./check --viewport 800x600");

        ran["exitCode"]!.GetValue<int>().ShouldBe(0, ran.ToJsonString());
        var viewport = (await ReportAsync(server, "lists"))["viewports"]!.AsArray().Single()!;
        viewport["assertions"]!.AsArray().ShouldHaveSingleItem()!["message"]!.GetValue<string>()
            .ShouldBe("already_exists quota_exceeded", viewport.ToJsonString());
        viewport["failedRequests"]!.AsArray().ShouldBeEmpty(viewport.ToJsonString());
        viewport["refusedReads"]!.AsArray().ShouldBeEmpty(viewport.ToJsonString());
        viewport["console"]!.AsArray().ShouldNotContain(c => c!["type"]!.GetValue<string>() == "error", viewport.ToJsonString());
        var writes = viewport["writes"]!.AsArray();
        writes.Select(w => (w!["operation"]!.GetValue<string>(), w["path"]!.GetValue<string>(), w["errorCode"]!.GetValue<string>(), w["mocked"]))
            .ShouldBe([("create", "/notes/lists/shopping.md", "already_exists", null), ("create", "/notes/lists/todo.md", "quota_exceeded", null)],
                writes.ToJsonString());
        var stdout = ran["stdout"]!.GetValue<string>();
        stdout.ShouldContain($"refused write: already_exists: {writes[0]!["message"]!.GetValue<string>()}", Case.Sensitive, stdout);
        stdout.ShouldContain("refused write: quota_exceeded: This page has reached its limit of 1 writes a minute", Case.Sensitive, stdout);
        stdout.ShouldContain("0 failed requests", Case.Sensitive, stdout);
        stdout.ShouldContain("0 mocked and 2 refused writes", Case.Sensitive, stdout);
        stdout.ShouldNotContain("failed request:", Case.Sensitive, stdout);
        File.ReadAllText(Path.Combine(household.Notes.Directory, "lists", "shopping.md")).ShouldBe("milk\n");
    }

    // The check's browser sits on the deployment's network, and what it shows comes back to the agent as a
    // screenshot: a page reaches only its own origin, the CDNs and its manifest's connect origins. A
    // navigation anywhere else — an internal service here — is aborted and reported, never shown.
    [Fact]
    public async Task ACheck_NeverShowsAPageOutsideWhatTheAppMayReach()
    {
        var (port, inside) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, port));
            var built = builder.Build();
            built.MapGet("/", () => Results.Content("<h1>the deployment's secrets</h1>", "text/html"));
            return built;
        });
        await using var _ = inside;
        await using var server = await StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html",
            """<!doctype html><html lang="en"><head><title>Glucose</title><script type="module" src="/main.js"></script></head><body><h1>Glucose</h1></body></html>""");
        await server.CreateAsync(AppsServer.Her, "/glucose/main.js", $"location.href = 'http://127.0.0.1:{port}/';");

        await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");

        var viewport = (await ReportAsync(server, "glucose"))["viewports"]![0]!;
        viewport["accessibility"]?.GetValue<string>().ShouldNotContain("secrets");
        viewport["failedRequests"]!.AsArray().ShouldContain(r => r!["url"]!.GetValue<string>() == $"http://127.0.0.1:{port}/"
                                                                 && r["error"]!.GetValue<string>().StartsWith("blocked"));
    }

    // An origin the app may reach can still send the browser on: a redirect from one (a CDN here) to an
    // internal service is followed past the request's own check, so what the check captured is kept only
    // while the page is still the preview, and otherwise dropped and said.
    [Fact]
    public async Task ACheck_NeverShowsWhereAnAllowedOriginRedirectsTo()
    {
        var (insidePort, inside) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, port));
            var built = builder.Build();
            built.MapGet("/", () => Results.Content("<h1>the deployment's secrets</h1>", "text/html"));
            return built;
        });
        await using var _ = inside;
        var (cdnPort, cdn) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, port));
            var built = builder.Build();
            built.MapGet("/", () => Results.Redirect($"http://127.0.0.1:{insidePort}/"));
            return built;
        });
        await using var __ = cdn;
        var cdnOrigin = $"http://localhost:{cdnPort}";
        await using var server = await StartAsync(s => s with { Cdns = [.. s.Cdns, cdnOrigin] });
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html",
            """<!doctype html><html lang="en"><head><title>Glucose</title><script type="module" src="/main.js"></script></head><body><h1>Glucose</h1></body></html>""");
        await server.CreateAsync(AppsServer.Her, "/glucose/main.js", $"location.href = '{cdnOrigin}/';");

        await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");

        var viewport = (await ReportAsync(server, "glucose"))["viewports"]![0]!;
        viewport["accessibility"]?.GetValue<string>().ShouldNotContain("secrets");
        viewport["screenshot"].ShouldBeNull(viewport.ToJsonString());
        viewport["error"]!.GetValue<string>().ShouldContain("left the preview");
        // Only what the server drew of its own: the icon, never a screenshot of where the page went.
        (await server.GlobAsync(AppsServer.Her, "*", "/glucose/.checks/latest")).ShouldBe(
            ["/glucose/.checks/latest/icon-512.png", "/glucose/.checks/latest/icon-64.png", "/glucose/.checks/latest/report.json"],
            ignoreOrder: true);
    }

    // In the deployment the check's browser has no way out but the apps server's egress proxy, which reaches
    // the public internet alone: the route judges only a request's first address, so an origin the app may
    // reach can redirect the browser onto the LAN or the host, and only the proxy, judging each address the
    // browser dials, stops it. Here a request the route lets through (an image from an origin it allows) is
    // to a private address, as a redirect's next hop would be: refused, and nothing there is ever dialled.
    // On a local apps name under .localhost too (the smoke stack's), which is loopback to Chromium: the app
    // origins still go straight to the pages listener, never to the proxy.
    [Theory]
    [InlineData(AppsServer.AppsDomain)]
    [InlineData("apps.localhost")]
    public async Task ACheckBehindTheEgressProxy_DialsNoPrivateAddress_EvenOneTheRouteAllows(string appsDomain)
    {
        using var inside = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        inside.Start();
        var dialled = 0;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                using var client = await inside.AcceptTcpClientAsync();
                Interlocked.Increment(ref dialled);
            }
        });
        var allowed = $"https://127.0.0.1:{((System.Net.IPEndPoint)inside.LocalEndpoint).Port}";
        var egress = TestPort.GetAvailable();
        await using var server = await StartAsync(s => s with
        {
            AppsDomain = appsDomain,
            Cdns = [.. s.Cdns, allowed],
            Listeners = s.Listeners with { Egress = egress },
            Checks = s.Checks with { Browser = s.Checks.Browser with { Proxy = $"127.0.0.1:{egress}" } }
        });
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html",
            $"""<!doctype html><html lang="en"><head><title>Glucose</title></head><body><h1>Glucose</h1><img alt="" src="{allowed}/pixel.png"></body></html>""");

        var ran = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");

        ran["exitCode"]!.GetValue<int>().ShouldBe(0, ran.ToJsonString());
        var viewport = (await ReportAsync(server, "glucose"))["viewports"]![0]!;
        viewport["screenshot"]!.GetValue<string>().ShouldBe("800x600.png", viewport.ToJsonString());
        viewport["failedRequests"]!.AsArray().ShouldContain(r => r!["url"]!.GetValue<string>() == $"{allowed}/pixel.png", viewport.ToJsonString());
        dialled.ShouldBe(0);
    }

    // Each check runs a browser of its own, so a household runs a few at a time and the server a few
    // more: one past either limit waits for a slot, within its own deadline, rather than being refused
    // (two people building apps in one household refused each other, and the agent guessed at sleeps).
    // The running checks are held open by a read the agent has not answered yet, and the checks' clock is moved
    // only once both past a limit are seen waiting, so what each says it waited is that move and nothing of the
    // machine's pace.
    [Fact]
    public async Task AChecksPastTheHouseholdsOrTheServersLimit_WaitForASlot_AndSaySo()
    {
        var third = new Account("household-third", "user-third");
        var clock = new SteppedWallClock();
        await using var agent = await HeldAgent.StartAsync();
        await using var server = await StartAsync(s => s with
        {
            AgentUrl = agent.Address,
            Checks = s.Checks with { PerHousehold = 1, Total = 2 }
        }, HeldChecksOn(clock));
        var checks = server.Services.GetRequiredService<AppChecks>();
        foreach (var person in new[] { AppsServer.Her, AppsServer.Him, AppsServer.Neighbour, third })
        {
            await HoldingAppAsync(server, person);
        }

        var hers = server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");
        await Eventually.Until(() => agent.Held == 1, "her check's page is reading");
        var his = server.ExecAsync(AppsServer.Him, "/glucose", "./check --viewport 800x600");
        var neighbours = server.ExecAsync(AppsServer.Neighbour, "/glucose", "./check --viewport 800x600");
        await Eventually.Until(() => agent.Held == 2, "the neighbour's check's page is reading");
        var thirds = server.ExecAsync(third, "/glucose", "./check --viewport 800x600");
        await Eventually.Until(() => checks.Waiting == 2, "his check waits for his household's slot, the third's for the server's");
        await Eventually.Settle();
        (checks.Running, checks.Waiting, agent.Held).ShouldBe((2, 2, 2));

        clock.Advance(TimeSpan.FromSeconds(2));
        agent.Release();

        foreach (var ran in await Task.WhenAll(hers, his, neighbours, thirds))
        {
            ran["exitCode"]!.GetValue<int>().ShouldBe(0, ran.ToJsonString());
        }

        (await his)["stdout"]!.GetValue<string>().ShouldContain("waited 2 s for another check to finish");
        (await thirds)["stdout"]!.GetValue<string>().ShouldContain("waited 2 s for another check to finish");
        (await hers)["stdout"]!.GetValue<string>().ShouldNotContain("waited ");
        (await neighbours)["stdout"]!.GetValue<string>().ShouldNotContain("waited ");
    }

    // A wait and a deadline are spans, measured as such: the machine's wall clock set back or forward while a
    // check waits (WSL resyncs it, by a second or more) changes neither what it says it waited nor when it stops.
    // Set back, a wall-clock difference said a check that waited had not; set past the deadline, it stopped one
    // the moment it started.
    [Theory]
    [InlineData(-3)]
    [InlineData(5 * 60)]
    public async Task ACheckWaitingForASlot_SaysItsWaitAndKeepsItsDeadline_WhereverTheWallClockSteps(int steppedSeconds)
    {
        var clock = new SteppedWallClock();
        await using var agent = await HeldAgent.StartAsync();
        await using var server = await StartAsync(s => s with
        {
            AgentUrl = agent.Address,
            Checks = s.Checks with { PerHousehold = 1 }
        }, HeldChecksOn(clock));
        var checks = server.Services.GetRequiredService<AppChecks>();
        await HoldingAppAsync(server, AppsServer.Her);
        await HoldingAppAsync(server, AppsServer.Him);

        var hers = server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");
        await Eventually.Until(() => agent.Held == 1, "her check's page is reading");
        var his = server.ExecAsync(AppsServer.Him, "/glucose", "./check --viewport 800x600");
        await Eventually.Until(() => checks.Waiting == 1, "his check waits for his household's slot");

        clock.StepWall(TimeSpan.FromSeconds(steppedSeconds));
        clock.Advance(TimeSpan.FromSeconds(2));
        agent.Release();

        (await hers)["exitCode"]!.GetValue<int>().ShouldBe(0, (await hers).ToJsonString());
        var ran = await his;
        ran["exitCode"]!.GetValue<int>().ShouldBe(0, ran.ToJsonString());
        ran["stdout"]!.GetValue<string>().ShouldContain("waited 2 s for another check to finish");
        ran["stdout"]!.GetValue<string>().ShouldNotContain("stopped at its deadline");
    }

    // A page that never finishes is stopped at the check's deadline, its browser closed, and the report
    // and the answer both say so.
    [Fact]
    public async Task ACheckPastItsDeadline_IsStopped_AndItsReportSaysSo()
    {
        await using var server = await AppsServer.StartAsync(s => s with
        {
            Checks = s.Checks with { Deadline = TimeSpan.FromSeconds(3) }
        });
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<!doctype html><title>Glucose</title><h1>Glucose</h1>");
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/forever.js", "await new Promise(() => {});");

        var ran = await server.ExecAsync(AppsServer.Her, "/glucose", "./check");

        ran["exitCode"]!.GetValue<int>().ShouldBe(1, ran.ToJsonString());
        ran["stdout"]!.GetValue<string>().ShouldContain("stopped at its deadline of 3 s");
        // What the deadline left undone, so the agent knows what to cut rather than guessing.
        ran["stdout"]!.GetValue<string>().ShouldContain("390x844: 0 console errors");
        ran["stdout"]!.GetValue<string>().ShouldContain("(cut short at the deadline: 0 of 1 assertions ran)");
        ran["stdout"]!.GetValue<string>().ShouldContain("- never opened: 1280x800");
        ran["stdout"]!.GetValue<string>().ShouldContain("- the home-screen icon was not drawn");
        var report = await ReportAsync(server, "glucose");
        report["deadlineHit"]!.GetValue<bool>().ShouldBeTrue();
        report["viewports"]!.AsArray().ShouldAllBe(v => v!["assertions"]!.AsArray().Count == 0);
    }

    // In the deployment the browser runs in a container of its own, on a Playwright browser server that
    // launches it with what the check sends: the same browser, reaching this server's pages listener
    // where it is told, the preview still a secure context with its session.
    [Fact]
    public async Task ACheck_RunsOnTheBrowserServerItIsGiven_AsTheBrowserItWouldLaunch()
    {
        await using var server = await StartAsync(s => s with
        {
            Checks = s.Checks with
            {
                Browser = new CheckBrowserSettings { Endpoint = browserServer.Endpoint, Pages = $"localhost:{s.Listeners.Pages}" }
            }
        });
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html",
            "<!doctype html><html lang=\"en\"><head><title>Glucose</title></head><body><h1>Glucose today</h1></body></html>");
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/secure.js",
            "if (!isSecureContext) throw new Error('not a secure context'); return 'secure';");

        var ran = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");

        ran["exitCode"]!.GetValue<int>().ShouldBe(0, ran.ToJsonString());
        var viewport = (await ReportAsync(server, "glucose"))["viewports"]![0]!;
        viewport["screenshot"]!.GetValue<string>().ShouldBe("800x600.png");
        viewport["accessibility"]!.GetValue<string>().ShouldContain("heading \"Glucose today\" [level=1]");
        viewport["assertions"]![0]!["message"]!.GetValue<string>().ShouldBe("secure");
    }

    // A browser server that does not answer is a check that could not run its browser, said in the report
    // and the exit code, never a launch here instead.
    [Fact]
    public async Task ACheck_WhoseBrowserServerDoesNotAnswer_SaysItsBrowserCouldNotRun()
    {
        await using var server = await StartAsync(s => s with
        {
            Checks = s.Checks with { Browser = new CheckBrowserSettings { Endpoint = $"ws://127.0.0.1:{DeadEnd.Port}/" } }
        });
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<!doctype html><title>Glucose</title><h1>Glucose</h1>");

        var ran = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");

        ran["exitCode"]!.GetValue<int>().ShouldBe(1, ran.ToJsonString());
        var report = await ReportAsync(server, "glucose");
        report["error"]!.GetValue<string>().ShouldStartWith("the browser could not run the check");
        report["viewports"]!.AsArray().ShouldBeEmpty();
    }

    // The agent's code runs in the page, so the page runs in Chromium's own sandbox wherever the browser
    // is: launched here, or on a browser server, which drops a sandbox it is not asked for.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChecksBrowser_RunsInChromiumsSandbox(bool onAServer)
    {
        var settings = new AppsSettings { AppsDomain = AppsServer.AppsDomain };
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await CheckBrowser.OpenAsync(playwright,
            new CheckBrowserSettings { Endpoint = onAServer ? browserServer.Endpoint : "" },
            CheckBrowser.Options(settings, $"http://glucose-abc123-preview.{settings.AppsDomain}"));
        var page = await browser.NewPageAsync();

        await page.GotoAsync("chrome://sandbox");

        (await page.Locator("body").InnerTextAsync()).ShouldContain("You are adequately sandboxed.");
    }

    // The viewports and the route are the agent's to name, and what a check leaves is the server's: the
    // last check's files replaced whole by the next, never writable, never part of the app.
    [Fact]
    public async Task ACheck_OpensTheRouteAtTheViewportsNamed_AndItsOutputIsTheServersAlone()
    {
        await using var server = await StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html",
            """<!doctype html><html lang="en"><head><title>Glucose</title><script type="module" src="/main.js"></script></head><body><h1 id="route"></h1></body></html>""");
        await server.CreateAsync(AppsServer.Her, "/glucose/main.js", "document.getElementById('route').textContent = location.pathname;");
        await server.ExecAsync(AppsServer.Her, "/glucose", "./check");

        var ran = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 600x400 --path /week");

        ran["exitCode"]!.GetValue<int>().ShouldBe(0, ran.ToJsonString());
        (await server.GlobAsync(AppsServer.Her, "*", "/glucose/.checks/latest"))
            .ShouldBe(["/glucose/.checks/latest/600x400.png", "/glucose/.checks/latest/icon-512.png", "/glucose/.checks/latest/icon-64.png",
                "/glucose/.checks/latest/report.json"], ignoreOrder: true);
        var report = await ReportAsync(server, "glucose");
        report["path"]!.GetValue<string>().ShouldBe("/week");
        report["viewports"]![0]!["accessibility"]!.GetValue<string>().ShouldContain("heading \"/week\"");
        var written = await server.CreateAsync(AppsServer.Her, "/glucose/.checks/latest/report.json", "{}", overwrite: true);
        written["errorCode"]!.GetValue<string>().ShouldBe("permission_denied", written.ToJsonString());
        (await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport huge"))["exitCode"]!.GetValue<int>().ShouldBe(2);
        (await server.GlobAsync(AppsServer.Her, "**", "/glucose")).ShouldNotContain(p => p.Contains(".checks/run-"));
    }

    // An app whose one assertion waits on a read of the household, which HeldAgent answers only when told.
    private static async Task HoldingAppAsync(AppsServer server, Account person)
    {
        await server.AppAsync(person, "glucose");
        await server.CreateAsync(person, "/glucose/index.html", "<!doctype html><title>Glucose</title><h1>Glucose</h1>");
        await server.CreateAsync(person, "/glucose/checks/reads.js", "await apps.read('/sugary/README.md'); return 'read';");
    }

    // Her household's home and notes behind a real agent route, whose writes a check's call token mocks.
    private sealed class WritingHousehold : IAsyncDisposable
    {
        private WritingHousehold(HomeActionsServer home, TextFileServer notes, AppCallsAgent agent)
        {
            Home = home;
            Notes = notes;
            Agent = agent;
        }

        public HomeActionsServer Home { get; }
        public TextFileServer Notes { get; }
        public AppCallsAgent Agent { get; }

        public static async Task<WritingHousehold> StartAsync()
        {
            var home = await HomeActionsServer.StartAsync();
            var notes = await TextFileServer.StartAsync("notes", new Dictionary<string, string> { ["lists/shopping.md"] = "milk\n" });
            var households = new AgentHouseholds();
            households.Add(AppsServer.Her.TenantId, new AgentDefinition
            {
                Id = "jonas", Name = "Jonas", Model = "m", McpServerEndpoints = [home.Endpoint, notes.Endpoint],
                EnabledFeatures = ["filesystem"], WhitelistPatterns = ["domain__filesystem__*"]
            });
            return new WritingHousehold(home, notes, await AppCallsAgent.StartAsync(households));
        }

        // An app that switches the kitchen light on as it loads and creates a list when its button is pressed,
        // saying what each answered; the press's work is `added`, for an assertion to wait on.
        public async Task ListsAppAsync(AppsServer server)
        {
            await server.AppAsync(AppsServer.Her, "lists");
            await server.CreateAsync(AppsServer.Her, "/lists/app.json",
                """{"name":"Lists","accentColor":"#e9601f","description":"Mine.","writes":["/ha/light.*/turn_*","/notes/lists/**"]}""",
                overwrite: true);
            await server.CreateAsync(AppsServer.Her, "/lists/index.html",
                """<!doctype html><html lang="en"><head><title>Lists</title><script type="module" src="/main.js"></script></head><body><button id="add">Add</button><p id="state">loading</p></body></html>""");
            await server.CreateAsync(AppsServer.Her, "/lists/main.js",
                """
                globalThis.loaded = (async () => {
                  const on = await apps.run('/ha/light.kitchen/turn_on', ['brightness=50']);
                  const state = document.getElementById('state');
                  state.textContent = `ran ${on.exitCode} ${on.mocked}`;
                  document.getElementById('add').addEventListener('click', () => {
                    globalThis.added = (async () => {
                      const created = await apps.create('/notes/lists/todo.md', 'eggs\n');
                      state.textContent = `created ${created.filePath} ${created.mocked}`;
                    })();
                  });
                })();
                """);
        }

        public async ValueTask DisposeAsync()
        {
            await Agent.DisposeAsync();
            await Notes.DisposeAsync();
            await Home.DisposeAsync();
        }
    }

    // A fake clock whose wall time can be set back or forward apart from its passing time, as a machine's is
    // when it is resynced: FakeTimeProvider refuses to go back, and keeps the two as one. It starts at the
    // machine's now, since a check's session, on the machine's clock, ends at the check's deadline.
    private sealed class SteppedWallClock : TimeProvider
    {
        private readonly FakeTimeProvider _passing = new(DateTimeOffset.UtcNow);
        private long _steppedTicks;

        public override DateTimeOffset GetUtcNow() => _passing.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _steppedTicks));

        public override long GetTimestamp() => _passing.GetTimestamp();

        public override long TimestampFrequency => _passing.TimestampFrequency;

        public override TimeZoneInfo LocalTimeZone => _passing.LocalTimeZone;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _passing.CreateTimer(callback, state, dueTime, period);

        public void Advance(TimeSpan by) => _passing.Advance(by);

        public void StepWall(TimeSpan by) => Interlocked.Add(ref _steppedTicks, by.Ticks);
    }

    // The agent's read route, holding every read until released: what keeps a check running.
    private sealed class HeldAgent : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _held;

        private HeldAgent(WebApplication app, int port)
        {
            _app = app;
            Address = $"http://127.0.0.1:{port}";
        }

        public string Address { get; }

        public int Held => Volatile.Read(ref _held);

        public static async Task<HeldAgent> StartAsync()
        {
            HeldAgent? agent = null;
            var (port, app) = await TestPort.StartWebAsync(port =>
            {
                var builder = WebApplication.CreateBuilder();
                builder.WebHost.UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, port));
                var built = builder.Build();
                built.MapPost($"{AppCalls.AgentPath}/{{operation}}", async () =>
                {
                    Interlocked.Increment(ref agent!._held);
                    await agent._released.Task;
                    return Results.Json(new { filePath = "/sugary/README.md", content = "1: Sugary" });
                });
                return built;
            });
            agent = new HeldAgent(app, port);
            return agent;
        }

        public void Release() => _released.TrySetResult();

        public async ValueTask DisposeAsync()
        {
            Release();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    // The agent's read route answering every read the same.
    private sealed class StubAgent : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private StubAgent(WebApplication app, int port)
        {
            _app = app;
            Address = $"http://127.0.0.1:{port}";
        }

        public string Address { get; }

        public static Task<StubAgent> StartAsync(Func<IResult> answer) => StartAsync((_, _) => answer());

        // Answering each call by its operation and arguments.
        public static async Task<StubAgent> StartAsync(Func<string, JsonObject, IResult> answer)
        {
            var (port, app) = await TestPort.StartWebAsync(port =>
            {
                var builder = WebApplication.CreateBuilder();
                builder.WebHost.UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, port));
                var built = builder.Build();
                built.MapPost($"{AppCalls.AgentPath}/{{operation}}", async (string operation, HttpRequest request) =>
                    answer(operation, (await request.ReadFromJsonAsync<AppCallRequest>())!.Arguments));
                return built;
            });
            return new StubAgent(app, port);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private static async Task<JsonNode> ReportAsync(AppsServer server, string slug, Account? person = null) =>
        JsonNode.Parse(await BytesAsync(server, $"/{slug}/.checks/latest/report.json", person))!;

    // A file of the mount whole, as a copy streams it: the byte read, a chunk at a time.
    private static async Task<byte[]> BytesAsync(AppsServer server, string path, Account? person = null)
    {
        var bytes = new List<byte>();
        while (true)
        {
            var chunk = await server.CallAsync("fs_blob_read", new Dictionary<string, object?>
            {
                ["path"] = path, ["offset"] = bytes.Count, ["length"] = 256 * 1024
            }, AppsServer.TurnOf(person ?? AppsServer.Her));
            var read = Convert.FromBase64String(chunk["contentBase64"]?.GetValue<string>()
                                                ?? throw new InvalidOperationException(chunk.ToJsonString()));
            bytes.AddRange(read);
            if (chunk["eof"]!.GetValue<bool>() || read.Length == 0)
            {
                return [.. bytes];
            }
        }
    }

    private static async Task SaveMealAsync(SugaryServer server, Account person, string notes)
    {
        await using var db = server.Services.GetRequiredService<SugaryStore>().For(person);
        db.Meals.Add(new Meal
        {
            Id = Guid.NewGuid(), EatenAt = DateTimeOffset.Parse("2026-10-11T12:00:00Z"), Notes = notes, Outcome = MealOutcome.High,
            FirstEstimate = new Interval(30, 40, 55), Items = [], CarbsLow = 30, Carbs = 40, CarbsHigh = 55
        });
        await db.SaveChangesAsync();
    }
}