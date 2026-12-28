using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// `./check --parallel N`: each assertion file in a fresh page of its own, up to N at once (AppChecksTests says how
// a check is run here).
public sealed class AppChecksParallelTests : AppChecksBase
{
    private const string Reads = "await apps.read('/sugary/README.md'); return 'read';";

    // Both reads are held at once, so neither file waited for the other; each page is fresh, storage empty, and the
    // report lists the files in their own order, whichever ended first. Files run at once add up to more than the
    // check took: the answer says their time is together, beside what the check took of its deadline, so a suite past
    // five minutes of assertions does not read as one past its deadline.
    [Fact]
    public async Task AParallelCheck_RunsItsAssertionsAtOnce_EachInAFreshPage_ReportedInOrder_AndSaysTheirTimeIsTogether()
    {
        var clock = new SteppedWallClock();
        await using var agent = await HeldAgent.StartAsync();
        await using var server = await StartAsync(s => s with { AgentUrl = agent.Address }, HeldChecksOn(clock));
        await GlucoseAsync(server,
            ("a.js", $"localStorage.setItem('left', 'a'); globalThis.left = 'a'; {Reads}"),
            ("b.js", "if (globalThis.left || localStorage.getItem('left')) throw new Error('not a fresh page'); " + Reads),
            ("c.js", "if (globalThis.left || localStorage.getItem('left')) throw new Error('not a fresh page'); return 'fresh';"));

        var running = server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600 --parallel 2");
        await Eventually.Until(() => agent.Held == 2, "both assertions are reading at once");
        clock.Advance(TimeSpan.FromSeconds(42));
        agent.Release();
        var ran = await running;

        ran["exitCode"]!.GetValue<int>().ShouldBe(0, ran.ToJsonString());
        ran["stdout"]!.GetValue<string>().ShouldStartWith("checked the preview of glucose at / in 42 s of its 2 min:");
        ran["stdout"]!.GetValue<string>().ShouldContain("assertions 3 passed and 0 failed");
        ran["stdout"]!.GetValue<string>().ShouldContain(
            "\n  assertions took 84 s together, up to 2 at a time, the slowest: checks/a.js 42 s, checks/b.js 42 s, checks/c.js 0 s\n");
        ran["stdout"]!.GetValue<string>().ShouldNotContain("-after.png");
        var viewport = (await ReportAsync(server, "glucose"))["viewports"]![0]!;
        viewport["assertions"]!.AsArray().Select(a => a!["file"]!.GetValue<string>())
            .ShouldBe(["checks/a.js", "checks/b.js", "checks/c.js"]);
        viewport["finished"]!.GetValue<bool>().ShouldBeTrue();
        viewport["screenshot"]!.GetValue<string>().ShouldBe("800x600.png");
        viewport["screenshotAfter"].ShouldBeNull();
    }

    // Each page has its own writes: an assertion sees its own page's alone, though the other's are made meanwhile,
    // and the report says once what loading the page alone does, then what each assertion did beyond it.
    [Fact]
    public async Task AParallelAssertion_SeesItsOwnPagesWritesAlone_AndTheReportListsALoadsOnce()
    {
        await using var household = await WritingHousehold.StartAsync();
        await using var server = await StartAsync(s => s with { AgentUrl = household.Agent.Address });
        await household.ListsAppAsync(server);
        const string operations = "(await apps.writes()).writes.map(w => w.operation).join()";
        await server.CreateAsync(AppsServer.Her, "/lists/checks/adds.js",
            $"await globalThis.loaded; document.getElementById('add').click(); await globalThis.added; return {operations};");
        await server.CreateAsync(AppsServer.Her, "/lists/checks/adds-too.js",
            $"await globalThis.loaded; document.getElementById('add').click(); await globalThis.added; return {operations};");
        await server.CreateAsync(AppsServer.Her, "/lists/checks/loads.js", $"await globalThis.loaded; return {operations};");

        var ran = await server.ExecAsync(AppsServer.Her, "/lists", "./check --viewport 800x600 --parallel 3");

        ran["exitCode"]!.GetValue<int>().ShouldBe(0, ran.ToJsonString());
        var viewport = (await ReportAsync(server, "lists"))["viewports"]![0]!;
        viewport["assertions"]!.AsArray().Select(a => (a!["file"]!.GetValue<string>(), a["message"]!.GetValue<string>())).ShouldBe(
            [("checks/adds-too.js", "run,create"), ("checks/adds.js", "run,create"), ("checks/loads.js", "run")]);
        viewport["writes"]!.AsArray().Select(w => w!["operation"]!.GetValue<string>()).ShouldBe(["run", "create", "create"]);
    }

    // However many each check asks for, the server runs no more parallel pages than it is set to.
    [Fact]
    public async Task ParallelChecks_ShareTheServersPages()
    {
        var reading = 0;
        var most = 0;
        var gate = new Lock();
        await using var agent = await StubAgent.StartAsync((_, _) =>
        {
            lock (gate)
            {
                most = Math.Max(most, ++reading);
            }

            Thread.Sleep(TimeSpan.FromMilliseconds(150));
            lock (gate)
            {
                reading--;
            }

            return Results.Json(new { filePath = "/sugary/README.md", content = "1: Sugary" });
        });
        await using var server = await StartAsync(s => s with { AgentUrl = agent.Address, Checks = s.Checks with { ParallelPages = 1 } });
        await GlucoseAsync(server, ("a.js", Reads), ("b.js", Reads), ("c.js", Reads));

        var ran = await Task.WhenAll(
            server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600 --parallel 3"),
            server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 390x844 --parallel 3"));

        ran.ShouldAllBe(r => r["exitCode"]!.GetValue<int>() == 0, string.Join('\n', ran.Select(r => r.ToJsonString())));
        most.ShouldBe(1);
    }

    // The deadline closes every page at once, and each file it cut is named.
    [Fact]
    public async Task AParallelCheckPastItsDeadline_NamesEveryAssertionItCut()
    {
        var clock = new SteppedWallClock();
        await using var agent = await HeldAgent.StartAsync();
        await using var server = await StartAsync(s => s with { AgentUrl = agent.Address }, HeldChecksOn(clock));
        await GlucoseAsync(server, ("a.js", "return 'quick';"), ("b.js", Reads), ("c.js", Reads), ("d.js", Reads));

        var running = server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600 --parallel 2");
        await Eventually.Until(() => agent.Held == 2, "two assertions are waiting");
        clock.Advance(_generous);
        var ran = await running;

        ran["exitCode"]!.GetValue<int>().ShouldBe(1, ran.ToJsonString());
        ran["stdout"]!.GetValue<string>().ShouldContain(
            "(cut short at the deadline: 1 of 4 assertions ran, checks/b.js still running after 120 s, checks/c.js still running after 120 s)");
        var viewport = (await ReportAsync(server, "glucose"))["viewports"]![0]!;
        viewport["running"]!.AsArray().Select(r => r!["file"]!.GetValue<string>()).ShouldBe(["checks/b.js", "checks/c.js"]);
        viewport["finished"]!.GetValue<bool>().ShouldBeFalse();
    }

    [Theory]
    [InlineData("0")]
    [InlineData("5")]
    [InlineData("all")]
    public async Task AParallelOutsideItsBounds_IsRefusedNamingThem(string asked)
    {
        await using var server = await StartAsync();
        await GlucoseAsync(server);

        var ran = await server.ExecAsync(AppsServer.Her, "/glucose", $"./check --parallel {asked}");

        ran["exitCode"]!.GetValue<int>().ShouldBe(2, ran.ToJsonString());
        ran["stderr"]!.GetValue<string>().ShouldContain("--parallel is 1 to 4");
    }

    private static async Task GlucoseAsync(AppsServer server, params (string File, string Source)[] assertions)
    {
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", "<!doctype html><title>Glucose</title><h1>Glucose</h1>");
        foreach (var (file, source) in assertions)
        {
            await server.CreateAsync(AppsServer.Her, $"/glucose/checks/{file}", source);
        }
    }
}