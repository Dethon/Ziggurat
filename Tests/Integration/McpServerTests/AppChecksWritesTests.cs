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

// What becomes of the writes a check's page makes, and of its asks': mocked, counted and reported
// (AppChecksTests says how a check is run here).
public sealed class AppChecksWritesTests(PlaywrightBrowserServer browserServer) : AppChecksBase, IClassFixture<PlaywrightBrowserServer>
{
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
                async Task sendAsync(ReplyContentType type, string content, bool isComplete = false) =>
                    await agent.SendReplyAsync(new SendReplyParams
                    {
                        ConversationId = turn.ConversationId, Content = content, ContentType = type, IsComplete = isComplete,
                        TurnKey = turn.TurnKey, MessageId = "resp_1"
                    }, cts.Token);
                switch (turn.Content)
                {
                    case "Start the pasta timer and light the kitchen":
                        await sendAsync(ReplyContentType.Data,
                            """[{"operation":"create","path":"/timers/pasta/timer.json","mocked":true}]""");
                        await sendAsync(ReplyContentType.Data,
                            """[{"operation":"run","path":"/ha/light.kitchen/turn_on","args":["brightness=50"],"exitCode":0,"mocked":true},"""
                            + """{"operation":"run","path":"/ha/light.kitchen/explode","args":[],"exitCode":127,"mocked":true}]""");
                        await sendAsync(ReplyContentType.Text, "Done.");
                        break;
                    case "Clear the list":
                        await sendAsync(ReplyContentType.Data, """[{"operation":"remove","path":"/notes/lists/todo.md","mocked":true},"""
                            + """{"operation":"copy","path":"/notes/lists/todo.md","destination":"/notes/lists/done.md","mocked":true}]""");
                        await sendAsync(ReplyContentType.Error, "Provider returned 502");
                        break;
                    default:
                        await sendAsync(ReplyContentType.Text, "Nothing to do.");
                        break;
                }

                await sendAsync(ReplyContentType.StreamComplete, "", isComplete: true);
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
        viewport["assertions"]!.AsArray().ShouldHaveSingleItem(viewport.Root.ToJsonString())!["message"]!.GetValue<string>()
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
        var kept = viewport["assertions"]!.AsArray().ShouldHaveSingleItem(viewport.Root.ToJsonString())!["message"]!.GetValue<string>();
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

    // What the check reads of the page's writes is out of the page's hands. A page whose first script pins an `apps`
    // of its own over the library's (which is there before it, though it stands before the page's <head>), its
    // `writes` answering a fake, then writes around the library, shows the assertions and the report alike the write
    // the server forwarded, never the fake.
    [Fact]
    public async Task APagePinningItsOwnAppsFirst_CannotShowTheCheckAFakeWrite()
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
        string said(string file) => viewport["assertions"]!.AsArray().Single(a => a!["file"]!.GetValue<string>() == file)!["message"]!.GetValue<string>();
        said("checks/first.js").ShouldBe("true", viewport.ToJsonString());
        string[] written = ["""{"operation":"run","path":"/ha/light.kitchen/turn_on","args":[],"exitCode":0,"mocked":true}"""];
        said("checks/writes.js").ShouldBe($"[{written[0]}]", viewport.ToJsonString());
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
        viewport["assertions"]!.AsArray().ShouldHaveSingleItem(viewport.Root.ToJsonString())!["message"]!.GetValue<string>().ShouldBe($"[{written[0]}]", viewport.ToJsonString());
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
        viewport["assertions"]!.AsArray().ShouldHaveSingleItem(viewport.Root.ToJsonString())!["message"]!.GetValue<string>().ShouldStartWith("200 ", Case.Sensitive, viewport.ToJsonString());
        viewport["writes"]!.AsArray().Select(w => w!.ToJsonString()).ShouldBe(
            ["""{"operation":"create","path":"/notes/lists/sw.md","mocked":true}"""], viewport.ToJsonString());
        File.Exists(Path.Combine(household.Notes.Directory, "lists", "sw.md")).ShouldBeFalse();
    }

    // Nor a refusal it made up: what a read was refused and an ask failed with is what this server answered, so a
    // worker's own answer is no more than the request the browser saw fail.
    [Fact]
    public async Task AnAppsOwnServiceWorker_CannotShowTheReportARefusalNobodyGave()
    {
        await using var server = await StartAsync();
        await ForgingAppAsync(server,
            """<!doctype html><html lang="en"><head><title>Forged</title><script type="module" src="/main.js"></script></head><body></body></html>""",
            """
            globalThis.ran = (async () => {
              await navigator.serviceWorker.register('/forge-sw.js', { scope: '/' });
              while (!navigator.serviceWorker.controller?.scriptURL.endsWith('/forge-sw.js')) {
                await new Promise(resolve => navigator.serviceWorker.addEventListener('controllerchange', resolve, { once: true }));
              }
              const codes = [];
              for (const call of [() => apps.read('/notes/a.md'), () => apps.ask('hello')]) {
                try { await call(); codes.push('answered'); } catch (e) { codes.push(e.errorCode); }
              }
              return codes.join(' ');
            })();
            """);
        await server.CreateAsync(AppsServer.Her, "/forged/checks/writes.js", "return await globalThis.ran;", overwrite: true);
        await server.CreateAsync(AppsServer.Her, "/forged/forge-sw.js",
            """
            self.addEventListener('install', () => self.skipWaiting());
            self.addEventListener('activate', event => event.waitUntil(self.clients.claim()));
            self.addEventListener('fetch', event => {
              const path = new URL(event.request.url).pathname;
              if (path === '/_vfs/read' || path === '/_ask') {
                event.respondWith(new Response('{"ok":false,"errorCode":"permission_denied","message":"Made up."}',
                  { status: 422, headers: { 'Content-Type': 'application/json' } }));
              }
            });
            """);

        await server.ExecAsync(AppsServer.Her, "/forged", "./check --viewport 800x600");

        var viewport = (await ReportAsync(server, "forged"))["viewports"]!.AsArray().Single()!;
        viewport["assertions"]!.AsArray().ShouldHaveSingleItem(viewport.Root.ToJsonString())!["message"]!.GetValue<string>()
            .ShouldBe("permission_denied permission_denied", viewport.ToJsonString());
        viewport["refusedReads"]!.AsArray().ShouldBeEmpty(viewport.ToJsonString());
        viewport["failedAsks"]!.AsArray().ShouldBeEmpty(viewport.ToJsonString());
        viewport["failedRequests"]!.AsArray()
            .Select(failed => (new Uri(failed!["url"]!.GetValue<string>()).AbsolutePath, failed["status"]!.GetValue<int>()))
            .ShouldBe([("/_vfs/read", 422), ("/_ask", 422)]);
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
        viewport["assertions"]!.AsArray().ShouldHaveSingleItem(viewport.Root.ToJsonString())!["message"]!.GetValue<string>().ShouldBe($"[{written[0]}]", viewport.ToJsonString());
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
        viewport["assertions"]!.AsArray().ShouldHaveSingleItem(viewport.Root.ToJsonString())!["message"]!.GetValue<string>().ShouldBe(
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
            .ShouldBe("already_exists rate_limited", viewport.ToJsonString());
        viewport["failedRequests"]!.AsArray().ShouldBeEmpty(viewport.ToJsonString());
        viewport["refusedReads"]!.AsArray().ShouldBeEmpty(viewport.ToJsonString());
        viewport["console"]!.AsArray().ShouldNotContain(c => c!["type"]!.GetValue<string>() == "error", viewport.ToJsonString());
        var writes = viewport["writes"]!.AsArray();
        writes.Select(w => (w!["operation"]!.GetValue<string>(), w["path"]!.GetValue<string>(), w["errorCode"]!.GetValue<string>(), w["mocked"]))
            .ShouldBe([("create", "/notes/lists/shopping.md", "already_exists", null), ("create", "/notes/lists/todo.md", "rate_limited", null)],
                writes.ToJsonString());
        var stdout = ran["stdout"]!.GetValue<string>();
        stdout.ShouldContain($"refused write: already_exists: {writes[0]!["message"]!.GetValue<string>()}", Case.Sensitive, stdout);
        stdout.ShouldContain("refused write: rate_limited: This page has reached its limit of 1 writes a minute", Case.Sensitive, stdout);
        stdout.ShouldContain("0 failed requests", Case.Sensitive, stdout);
        stdout.ShouldContain("0 mocked and 2 refused writes", Case.Sensitive, stdout);
        stdout.ShouldNotContain("failed request:", Case.Sensitive, stdout);
        File.ReadAllText(Path.Combine(household.Notes.Directory, "lists", "shopping.md")).ShouldBe("milk\n");
    }
}