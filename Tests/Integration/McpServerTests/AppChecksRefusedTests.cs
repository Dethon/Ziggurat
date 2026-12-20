using System.Text.Json.Nodes;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// A check's household always answers, so what a page does when it does not was first seen on somebody's
// phone: of the errors eleven apps on prod reported, most were a refusal left unhandled or a null read where
// an answer was expected (2026-12-20). `./check --refuse <kind>` answers every call of that kind as a
// household that does not answer does, before anything is read, asked, written or counted. Real Chromium, as
// AppChecksTests; a class of its own for the browsers each case launches.
public sealed class AppChecksRefusedTests : AppChecksBase
{
    private const string Page =
        """<!doctype html><html lang="en"><head><title>Glucose</title><script type="module" src="/main.js"></script></head><body><p id="state">loading</p></body></html>""";

    // No agent stands behind this server: a read let through would be answered 503, a failed request and no
    // refused read. The suite proper asserts what a household's answers show, so only the files named run.
    // What the page leaves uncaught fails the check, and a pass under refusal is not one --failed remembers.
    [Fact]
    public async Task ACheckRefusingReads_AnswersEachAsAHouseholdNotAnswering_RunsOnlyTheFilesNamed_AndFailsOnWhatThePageLeftUncaught()
    {
        await using var server = await StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", Page);
        await server.CreateAsync(AppsServer.Her, "/glucose/main.js",
            """
            globalThis.loaded = (async () => {
              const state = document.getElementById('state');
              try {
                await apps.query('/sugary', 'select 1');
                state.textContent = 'read';
              } catch (e) {
                state.textContent = `${e.errorCode}: ${e.message}`;
              }
            })();
            """);
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/shown.js",
            """
            await globalThis.loaded;
            const state = document.getElementById('state').textContent;
            if (!state.startsWith('transient_dependency: ')) throw new Error(state);
            return state;
            """);
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/rows.js", "throw new Error('needs the household to answer');");

        var coped = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600 --refuse read --only shown.js");
        var report = await ReportAsync(server, "glucose");
        var unnamed = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600 --refuse read");
        var unnamedRan = (await ReportAsync(server, "glucose"))["viewports"]![0]!["assertions"]!.AsArray().Count;
        await server.CreateAsync(AppsServer.Her, "/glucose/main.js",
            "await apps.query('/sugary', 'select 1'); document.getElementById('state').textContent = 'read';", overwrite: true);
        var thrown = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600 --refuse read");
        var remembered = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --viewport 800x600 --failed");

        coped["exitCode"]!.GetValue<int>().ShouldBe(0, coped.ToJsonString());
        coped["stdout"]!.GetValue<string>().ShouldStartWith(
            "refused every read (transient_dependency, as a household that does not answer): a page that copes says so and throws nothing\n");
        report["refused"]!.AsArray().Select(kind => kind!.GetValue<string>()).ShouldBe(["read"]);
        var viewport = report["viewports"]!.AsArray().Single()!;
        viewport["failedRequests"]!.AsArray().ShouldBeEmpty(viewport.ToJsonString());
        viewport["refusedReads"]!.AsArray()
            .Select(r => (r!["operation"]!.GetValue<string>(), r["path"]!.GetValue<string>(), r["errorCode"]!.GetValue<string>()))
            .ShouldBe([("query", "/sugary", "transient_dependency")]);
        var shown = viewport["assertions"]!.AsArray().ShouldHaveSingleItem()!;
        shown["file"]!.GetValue<string>().ShouldBe("checks/shown.js");
        shown["passed"]!.GetValue<bool>().ShouldBeTrue(shown.ToJsonString());
        unnamed["exitCode"]!.GetValue<int>().ShouldBe(0, unnamed.ToJsonString());
        unnamedRan.ShouldBe(0);
        thrown["exitCode"]!.GetValue<int>().ShouldBe(1, thrown.ToJsonString());
        thrown["stdout"]!.GetValue<string>().ShouldContain("the page left 1 error uncaught at 800x600");
        remembered["stdout"]!.GetValue<string>().ShouldStartWith("ran the 2 of 2 files in checks/ that had not passed as they are now\n");
    }

    // An ask is refused before it is sent or counted, a write and a word about notifications are listed
    // refused where a check lists them, and the settings answer neither a value nor a save.
    [Fact]
    public async Task ACheckRefusingAsksWritesNotificationsAndSettings_AnswersEachSo_AndListsThemWhereACheckListsTheRefused()
    {
        await using var server = await StartAsync();
        await server.AppAsync(AppsServer.Her, "glucose");
        await server.CreateAsync(AppsServer.Her, "/glucose/index.html", Page);
        await server.CreateAsync(AppsServer.Her, "/glucose/main.js",
            """
            const codes = {};
            const tried = async (name, call) => {
              try { await call(); codes[name] = 'answered'; } catch (e) { codes[name] = e.errorCode; }
            };
            globalThis.loaded = (async () => {
              await tried('ask', () => apps.ask('hello'));
              await tried('write', () => apps.create('/timers/tea.json', '{}'));
              await tried('notify', () => apps.notifications.enable());
              await tried('get', () => apps.settings.get());
              await tried('set', () => apps.settings.set({ level: 1 }));
              document.getElementById('state').textContent = JSON.stringify(codes);
            })();
            """);
        await server.CreateAsync(AppsServer.Her, "/glucose/checks/codes.js",
            "await globalThis.loaded; return document.getElementById('state').textContent;");

        var ran = await server.ExecAsync(AppsServer.Her, "/glucose",
            "./check --viewport 800x600 --refuse ask --refuse write --refuse notify --refuse settings --only codes.js");
        var unknown = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --refuse everything");
        var failed = await server.ExecAsync(AppsServer.Her, "/glucose", "./check --refuse read --failed");

        ran["exitCode"]!.GetValue<int>().ShouldBe(0, ran.ToJsonString());
        ran["stdout"]!.GetValue<string>().ShouldStartWith("refused every ask, write, notify and settings (transient_dependency, ");
        var viewport = (await ReportAsync(server, "glucose"))["viewports"]!.AsArray().Single()!;
        viewport["assertions"]!.AsArray().ShouldHaveSingleItem()!["message"]!.GetValue<string>().ShouldBe(
            """{"ask":"transient_dependency","write":"transient_dependency","notify":"transient_dependency","get":"transient_dependency","set":"transient_dependency"}""");
        viewport["failedAsks"]!.AsArray().ShouldHaveSingleItem()!["errorCode"]!.GetValue<string>().ShouldBe("transient_dependency");
        var write = viewport["writes"]!.AsArray().ShouldHaveSingleItem()!;
        (write["operation"]!.GetValue<string>(), write["path"]!.GetValue<string>(), write["errorCode"]!.GetValue<string>())
            .ShouldBe(("create", "/timers/tea.json", "transient_dependency"));
        var notification = viewport["notifications"]!.AsArray().ShouldHaveSingleItem()!;
        (notification["operation"]!.GetValue<string>(), notification["errorCode"]!.GetValue<string>())
            .ShouldBe(("enable", "transient_dependency"));
        foreach (var refused in new[] { unknown, failed })
        {
            refused["exitCode"]!.GetValue<int>().ShouldBe(2, refused.ToJsonString());
            refused["stderr"]!.GetValue<string>().ShouldContain("[--refuse read|write|ask|notify|settings]...");
        }
    }
}