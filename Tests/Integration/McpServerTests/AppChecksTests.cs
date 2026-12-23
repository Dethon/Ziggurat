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
using Microsoft.Extensions.DependencyInjection.Extensions;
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
//
// What a check shows and reports. Three classes, since each case launches browsers and one chain of them
// all was two minutes of the full run: AppChecksWritesTests is what becomes of a page's writes, and
// AppChecksLimitsTests where a check may reach, how long it may take and where its browser runs.
public sealed class AppChecksTests : AppChecksBase
{
    private static readonly string[] _defaultShots = ["1280x800.png", "390x844.png"];

    // A driver is a process of its own, half a second and more to start, which every check started again for
    // a browser it closes with the check: one serves every check, and one that has gone is started again.
    [Fact]
    public async Task Checks_ShareOneDriver_AndOneThatWentIsReplaced()
    {
        // Its own, since the servers of the run share one.
        await using var driver = new CheckDriver();
        await using var server = await StartAsync(services: s => s.Replace(ServiceDescriptor.Singleton(driver)));
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<!doctype html><title>Glucose</title><h1>Glucose</h1>");

        (await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600"))["exitCode"]!.GetValue<int>().ShouldBe(0);
        (await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600"))["exitCode"]!.GetValue<int>().ShouldBe(0);
        driver.Started.ShouldBe(1);

        (await driver.GetAsync(CancellationToken.None)).Dispose();
        var ran = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");

        ran["exitCode"]!.GetValue<int>().ShouldBe(0, ran.ToJsonString());
        driver.Started.ShouldBe(2);
    }

    // A browser one check could not have is that check's: the driver still answers, and closing it would end the
    // browser of every other check running through it.
    [Fact]
    public async Task ABrowserOneCheckCouldNotHave_LeavesTheDriverToTheOthers()
    {
        await using var driver = new CheckDriver();
        var shared = await driver.GetAsync(CancellationToken.None);
        await using var others = await shared.Chromium.LaunchAsync();

        await Should.ThrowAsync<PlaywrightException>(() =>
            driver.OpenAsync(_ => throw new PlaywrightException("this check's browser server did not answer"), CancellationToken.None));

        others.IsConnected.ShouldBeTrue();
        (await driver.GetAsync(CancellationToken.None)).ShouldBeSameAs(shared);
        driver.Started.ShouldBe(1);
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

    // A suite outgrows its check: 39 commands on prod ran to a check's whole deadline in nine days, and after
    // each fix the agent named the files to run again by hand or ran them all (2026-12-20). --failed runs the
    // files that have not passed as they are: one that failed, one written since, one edited since it passed,
    // and each of them where the viewport is another. One that passed and is unchanged is not run again, and
    // once they all have, no browser opens.
    [Fact]
    public async Task ACheckOfTheFailed_RunsTheFilesThatHaveNotPassedAsTheyAre_AndNothingOnceTheyAllHave()
    {
        await using var server = await StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<!doctype html><title>Glucose</title><h1>Glucose</h1>");
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/one.js", "return 'one';");
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/two.js", "throw new Error('two');");
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/three.js", "return 'three';");
        var whole = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/two.js", "return 'two';", overwrite: true);
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/three.js", "return 'three, edited';", overwrite: true);
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/four.js", "return 'four';");

        var failed = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600 --failed");
        var ran = await RanAsync(server);
        var again = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --failed --viewport 800x600");
        var elsewhere = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 640x480 --failed");
        var ranElsewhere = await RanAsync(server);
        var named = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --failed --only one.js");

        whole["exitCode"]!.GetValue<int>().ShouldBe(1, whole.ToJsonString());
        failed["exitCode"]!.GetValue<int>().ShouldBe(0, failed.ToJsonString());
        failed["stdout"]!.GetValue<string>().ShouldStartWith("ran the 3 of 4 files in checks/ that had not passed as they are now\n");
        ran.ShouldBe(["checks/four.js", "checks/three.js", "checks/two.js"]);
        again["exitCode"]!.GetValue<int>().ShouldBe(0, again.ToJsonString());
        again["stdout"]!.GetValue<string>().ShouldBe(
            "nothing ran: each of the 4 files in checks/ has passed as it is now, at / on 800x600; .checks/latest/ is the last check's still\n");
        elsewhere["stdout"]!.GetValue<string>().ShouldStartWith("ran the 4 of 4 files in checks/ that had not passed as they are now\n");
        ranElsewhere.Count.ShouldBe(4);
        named["exitCode"]!.GetValue<int>().ShouldBe(2, named.ToJsonString());
        named["stderr"]!.GetValue<string>().ShouldContain("[--only <file>.js]... | --failed");
    }

    // The skill has an agent run every file before it publishes, and nothing said when one had not: a publish
    // says how the app's checks stand on what it serves, and serves it all the same.
    [Fact]
    public async Task APublish_SaysHowTheChecksStandOnWhatItServes_AndNeverWaitsOnThem()
    {
        await using var server = await StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<!doctype html><title>Glucose</title><h1>Glucose</h1>");
        var without = await PublishAsync(server);
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/one.js", "return 'one';");
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/two.js", "throw new Error('two');");
        await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/three.js", "return 'three';");

        var mixed = await PublishAsync(server);
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/two.js", "return 'two';", overwrite: true);
        await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600 --failed");
        await server.CreateAsync(AppsServer.Her, "/glucose/README.md", "What it is for.");
        var passed = await PublishAsync(server);
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<!doctype html><title>Glucose</title><h1>Now</h1>", overwrite: true);
        var stale = await PublishAsync(server);

        without.ShouldNotContain("checks");
        mixed.ShouldContain("1 of its 3 checks failed on this version: two.js\n");
        mixed.ShouldContain("1 of its 3 checks has never run as it is now: three.js\n");
        passed.ShouldContain("its 3 checks passed on this version\n");
        stale.ShouldContain("its 3 checks last ran before index.html changed: nothing says they pass on this version\n");
    }

    private static async Task<string> PublishAsync(AppsServer server)
    {
        var published = await server.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        published["exitCode"]!.GetValue<int>().ShouldBe(0, published.ToJsonString());
        return published["stdout"]!.GetValue<string>();
    }

    private static async Task<IReadOnlyList<string>> RanAsync(AppsServer server) =>
    [
        .. (await ReportAsync(server, "glucose"))["viewports"]![0]!["assertions"]!.AsArray().Select(a => a!["file"]!.GetValue<string>())
    ];

    // A check is of the preview, and still says what people met on the version being served, so a turn
    // changing an app learns of what broke since its last publish without being told to look.
    [Fact]
    public async Task ACheck_SaysWhatPeopleMetOnTheServedVersion_AndNothingOfAnAppNobodyReportedOn()
    {
        await using var server = await StartAsync();
        var id = AppsServer.IdIn(await server.AppAsync(AppsServer.Her, "glucose"));
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<!doctype html><title>Glucose</title><h1>Glucose</h1>");
        await server.ExecAsync(AppsServer.Her, "/glucose", "./publish");
        var quiet = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");
        var host = server.Published("glucose", id);
        using var reported = await server.ReportAsync(
            host, """{"kind":"error","message":"TypeError: rows is undefined","route":"/"}""", server.SessionFor(AppsServer.Her, host));

        var told = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");

        reported.StatusCode.ShouldBe(System.Net.HttpStatusCode.NoContent);
        quiet["stdout"]!.GetValue<string>().ShouldNotContain("runtime error");
        told["exitCode"]!.GetValue<int>().ShouldBe(0, told.ToJsonString());
        told["stdout"]!.GetValue<string>().ShouldContain("people met 1 runtime error on the served version (1 error; the newest at ");
        told["stdout"]!.GetValue<string>().ShouldEndWith("Z): read /glucose/errors\n");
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
    // Their outcome is the exit code, and the page as they left it is shown beside the page as it loaded.
    [Fact]
    public async Task EachAssertionFile_RunsInThePage_AndReportsPassOrFailWithItsMessage_AndThePageIsShownAfterThemToo()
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
        stdout.ShouldNotContain("the slowest");

        // The screenshot before the assertions shows the page as it loads; an assertion that drives it
        // somewhere (a story read to its end) is seen too, in a second one taken after them.
        (await ReportAsync(server, "glucose"))["viewports"]![0]!["screenshotAfter"]!.GetValue<string>().ShouldBe("800x600-after.png");
        (await BytesAsync(server, "/glucose/.checks/latest/800x600-after.png"))[..4].ShouldBe(new byte[] { 0x89, 0x50, 0x4E, 0x47 });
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

    // Asked nothing, a check shows the preview's first page at a phone and a desktop and reports each.
    // The viewports and the route are the agent's to name, and what a check leaves is the server's: the
    // last check's files replaced whole by the next, never writable, never part of the app.
    [Fact]
    public async Task ACheck_ShowsThePreviewAtAPhoneAndADesktop_OrTheRouteAtTheViewportsNamed_AndItsOutputIsTheServersAlone()
    {
        await using var server = await StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html",
            """<!doctype html><html lang="en"><head><title>Glucose</title><script type="module" src="/main.js"></script></head><body><h1 id="route"></h1></body></html>""");
        await server.CreateAsync(AppsServer.Her, "/glucose/main.js", "document.getElementById('route').textContent = location.pathname;");

        var plain = await server.ExecAsync(AppsServer.Her, "/glucose", "./check");

        plain["exitCode"]!.GetValue<int>().ShouldBe(0, plain.ToJsonString());
        plain["stdout"]!.GetValue<string>().ShouldContain("/glucose/.checks/latest/");
        (await server.GlobAsync(AppsServer.Her, "*", "/glucose/.checks/latest"))
            .ShouldBe([.. _defaultShots.Select(s => $"/glucose/.checks/latest/{s}"), "/glucose/.checks/latest/icon-512.png",
                "/glucose/.checks/latest/icon-64.png", "/glucose/.checks/latest/report.json"], ignoreOrder: true);
        foreach (var shot in _defaultShots)
        {
            (await BytesAsync(server, $"/glucose/.checks/latest/{shot}"))[..8]
                .ShouldBe(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, shot);
        }

        var first = await ReportAsync(server, "glucose");
        first["deadlineHit"]!.GetValue<bool>().ShouldBeFalse();
        var viewports = first["viewports"]!.AsArray();
        viewports.Select(v => v!["screenshot"]!.GetValue<string>()).ShouldBe(["390x844.png", "1280x800.png"]);
        viewports.ShouldAllBe(v => v!["accessibility"]!.GetValue<string>().Contains("heading \"/\" [level=1]"));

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
}