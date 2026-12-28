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
using McpServerApps.Store;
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

// Where a check may reach, how long it may take and wait, and where its browser runs
// (AppChecksTests says how a check is run here).
public sealed class AppChecksLimitsTests(PlaywrightBrowserServer browserServer) : AppChecksBase, IClassFixture<PlaywrightBrowserServer>
{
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

        var checkedApp = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");

        // Nothing of the page was seen, so it is no pass, and the answer says why without a read of the report.
        checkedApp["exitCode"]!.GetValue<int>().ShouldBe(1);
        checkedApp["stdout"]!.GetValue<string>().ShouldContain("  failed: the page left the preview");

        var viewport = (await ReportAsync(server, "glucose"))["viewports"]![0]!;
        viewport["accessibility"]?.GetValue<string>().ShouldNotContain("secrets");
        viewport["screenshot"].ShouldBeNull(viewport.ToJsonString());
        viewport["error"]!.GetValue<string>().ShouldContain("left the preview");
        // Only what the server drew of its own: the icon, never a screenshot of where the page went.
        (await server.GlobAsync(AppsServer.Her, "*", "/glucose/.checks/latest")).ShouldBe(
            ["/glucose/.checks/latest/icon-512.png", "/glucose/.checks/latest/icon-64.png", "/glucose/.checks/latest/report.json"],
            ignoreOrder: true);
    }

    // A page the browser would not open was called one that left the preview, and what the browser said of it was lost.
    [Fact]
    public async Task ACheckOfWhatTheBrowserCannotOpen_SaysWhatTheBrowserSaid()
    {
        await using var server = await StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<!doctype html><title>Glucose</title><h1>Glucose</h1>");
        await server.CreateAsync(AppsServer.Her, "/glucose/readings.zip", "not shown, downloaded");
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/title.js", "return document.title;");

        var checkedApp = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600 --path /readings.zip");

        checkedApp["exitCode"]!.GetValue<int>().ShouldBe(1);
        var said = checkedApp["stdout"]!.GetValue<string>();
        said.ShouldContain("  failed: the page could not be opened: ");
        said.ShouldContain("Download is starting");
        said.ShouldNotContain("left the preview");
    }

    // The first load is interrupted, which the browser calls an error, and what the check shows is still the app's.
    [Fact]
    public async Task APageThatGoesToARouteOfItsOwnAsItLoads_IsCheckedThere()
    {
        await using var server = await StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html",
            """<!doctype html><html lang="en"><head><title>Glucose</title><script type="module" src="/main.js"></script></head><body><h1>Glucose</h1></body></html>""");
        await server.CreateAsync(AppsServer.Her, "/glucose/main.js", "if (location.pathname === '/') location.replace('/today');");

        var checkedApp = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");

        var viewport = (await ReportAsync(server, "glucose"))["viewports"]![0]!;
        viewport["error"].ShouldBeNull(viewport.ToJsonString());
        viewport["accessibility"]!.GetValue<string>().ShouldContain("Glucose");
        checkedApp["exitCode"]!.GetValue<int>().ShouldBe(0, checkedApp.ToJsonString());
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
        using var inside = TestPort.Listen();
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
        await using var server = await StartAsync(s => s with
        {
            AppsDomain = appsDomain,
            Cdns = [.. s.Cdns, allowed],
            Checks = s.Checks with { Browser = s.Checks.Browser with { Proxy = $"127.0.0.1:{s.Listeners.Egress}" } }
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

    // An app deleted while its check waited for a slot is gone: the check made its directory again, with nothing in it
    // but the check's own, and nobody could delete that.
    [Fact]
    public async Task ACheckWhoseAppWasDeletedAsItWaited_FindsNoApp_AndLeavesNothingOfIt()
    {
        await using var agent = await HeldAgent.StartAsync();
        await using var server = await StartAsync(s => s with
        {
            AgentUrl = agent.Address,
            Checks = s.Checks with { PerHousehold = 1 }
        }, HeldChecksOn(TimeProvider.System));
        await HoldingAppAsync(server, AppsServer.Her);
        await server.AppAsync(AppsServer.Her, "recipes");
        var store = server.Services.GetRequiredService<BuiltAppStore>();
        var recipes = (await store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single(app => app.Slug == "recipes");

        var running = server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");
        await Eventually.Until(() => agent.Held == 1, "the first check's page is reading");
        var waiting = server.ExecAsync(AppsServer.Her, "/recipes", "./check --viewport 800x600");
        await Eventually.Until(() => server.Services.GetRequiredService<AppChecks>().Waiting == 1, "the other app's check waits for the slot");
        await server.CallAsync("fs_delete", new Dictionary<string, object?> { ["path"] = "/recipes" }, AppsServer.TurnOf(AppsServer.Her));
        agent.Release();
        await running;

        (await waiting)["errorCode"]!.GetValue<string>().ShouldBe(ToolError.Codes.NotFound, (await waiting).ToJsonString());
        Directory.Exists(Path.GetDirectoryName(store.ChecksDirectory(recipes))).ShouldBeFalse();
    }

    // A page that never finishes is stopped at the check's deadline, its browser closed, and the report
    // and the answer both say so. The deadline is the checks' clock's, moved past it once the assertion is
    // waiting: three real seconds were less than a loaded machine took to open the browser.
    // A page that logs on every row fills what a report keeps before the error that breaks it.
    [Fact]
    public async Task AnErrorPastWhatAReportKeepsOfTheConsole_IsInIt()
    {
        await using var server = await StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html",
            """<!doctype html><html lang="en"><head><title>Glucose</title><script type="module" src="/main.js"></script></head><body><p>Glucose</p></body></html>""");
        await server.CreateAsync(AppsServer.Her, "/glucose/main.js",
            "for (let i = 0; i < 250; i++) console.log(`row ${i}`); throw new Error('the chart never drew');");

        var checkedApp = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");

        checkedApp["stdout"]!.GetValue<string>().ShouldContain("800x600: 1 console errors");
        var console = (await ReportAsync(server, "glucose"))["viewports"]![0]!["console"]!.AsArray();
        console.Count.ShouldBe(200);
        console[0]!["text"]!.GetValue<string>().ShouldBe("row 0");
        console[^1]!["text"]!.GetValue<string>().ShouldContain("the chart never drew");
    }

    [Fact]
    public async Task ACheckPastItsDeadline_IsStopped_AndItsReportSaysSo()
    {
        var clock = new SteppedWallClock();
        await using var agent = await HeldAgent.StartAsync();
        await using var server = await StartAsync(s => s with { AgentUrl = agent.Address }, HeldChecksOn(clock));
        await HoldingAppAsync(server, AppsServer.Her);

        var running = server.ExecAsync(AppsServer.Her, "/glucose", "./check");
        await Eventually.Until(() => agent.Held == 1, "the check's one assertion is waiting");
        clock.Advance(_generous);
        var ran = await running;

        ran["exitCode"]!.GetValue<int>().ShouldBe(1, ran.ToJsonString());
        ran["stdout"]!.GetValue<string>().ShouldContain("stopped at its deadline of 2 min");
        // What the deadline left undone, so the agent knows what to cut rather than guessing.
        ran["stdout"]!.GetValue<string>().ShouldContain("390x844: 0 console errors");
        ran["stdout"]!.GetValue<string>().ShouldContain("(cut short at the deadline: 0 of 1 assertions ran, checks/reads.js still running after 120 s)");
        ran["stdout"]!.GetValue<string>().ShouldContain("- never opened: 1280x800");
        ran["stdout"]!.GetValue<string>().ShouldContain("- the home-screen icon was not drawn");
        var report = await ReportAsync(server, "glucose");
        report["deadlineHit"]!.GetValue<bool>().ShouldBeTrue();
        report["viewports"]!.AsArray().ShouldAllBe(v => v!["assertions"]!.AsArray().Count == 0);
        report["viewports"]![0]!["running"]!.ToJsonString().ShouldBe("""[{"file":"checks/reads.js","took":"00:02:00"}]""");
    }

    // Where a check's assertions took long, its answer names the slowest, so the agent makes those quicker rather
    // than guessing which, and says how much of its deadline the check took; the report has every one's time. On
    // the checks' clock, which only the test moves.
    [Fact]
    public async Task ACheckWhoseAssertionsTookLong_NamesTheSlowest_AndReportsEachOnesTime()
    {
        var clock = new SteppedWallClock();
        await using var agent = await HeldAgent.StartAsync();
        await using var server = await StartAsync(s => s with { AgentUrl = agent.Address }, HeldChecksOn(clock));
        await HoldingAppAsync(server, AppsServer.Her);
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/title.js", "return document.title;");

        var running = server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600");
        await Eventually.Until(() => agent.Held == 1, "the check's slow assertion is waiting");
        clock.Advance(TimeSpan.FromSeconds(42));
        agent.Release();
        var ran = await running;

        ran["exitCode"]!.GetValue<int>().ShouldBe(0, ran.ToJsonString());
        ran["stdout"]!.GetValue<string>().ShouldStartWith("checked the preview of glucose at / in 42 s of its 2 min:");
        ran["stdout"]!.GetValue<string>().ShouldContain("\n  assertions took 42 s, the slowest: checks/reads.js 42 s, checks/title.js 0 s\n");
        (await ReportAsync(server, "glucose"))["viewports"]![0]!["assertions"]!.AsArray()
            .Select(a => (a!["file"]!.GetValue<string>(), a["took"]!.GetValue<string>()))
            .ShouldBe([("checks/reads.js", "00:00:42"), ("checks/title.js", "00:00:00")]);
    }

    // Files run at once add up to more than the check took: the answer says their time is together, beside what the
    // check took of its deadline, so a suite past five minutes of assertions does not read as one past its deadline.
    [Fact]
    public async Task AParallelCheckWhoseAssertionsTookLong_SaysTheirTimeIsTogether()
    {
        var clock = new SteppedWallClock();
        await using var agent = await HeldAgent.StartAsync();
        await using var server = await StartAsync(s => s with { AgentUrl = agent.Address }, HeldChecksOn(clock));
        await HoldingAppAsync(server, AppsServer.Her);
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/reads-again.js", "await apps.read('/sugary/README.md'); return 'read';");

        var running = server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600 --parallel 2");
        await Eventually.Until(() => agent.Held == 2, "both slow assertions are waiting at once");
        clock.Advance(TimeSpan.FromSeconds(42));
        agent.Release();
        var ran = await running;

        ran["exitCode"]!.GetValue<int>().ShouldBe(0, ran.ToJsonString());
        ran["stdout"]!.GetValue<string>().ShouldStartWith("checked the preview of glucose at / in 42 s of its 2 min:");
        ran["stdout"]!.GetValue<string>().ShouldContain(
            "\n  assertions took 84 s together, up to 2 at a time, the slowest: checks/reads-again.js 42 s, checks/reads.js 42 s\n");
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
}