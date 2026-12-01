using System.Text.Json.Nodes;
using Domain.Apps;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// A check of an app that notifies: its page acts as though notifications were turned on and sent, in real
// Chromium, and the report lists what it would have done from this server's
// own record, while nothing is turned on for anybody, told or counted.
public class AppsNotificationsCheckTests : AppsNotificationsDriver
{
    private const string Page =
        """
        globalThis.said = [];
        const permission = Notification.requestPermission;
        Notification.requestPermission = (...args) => { globalThis.said.push('ASKED'); return permission.apply(Notification, args); };
        for (const method of ['getSubscription', 'subscribe']) {
          const real = PushManager.prototype[method];
          PushManager.prototype[method] = function (...args) { globalThis.said.push('TOUCHED ' + method); return real.apply(this, args); };
        }
        """;

    [Fact]
    public async Task ACheckedPage_TurnsThemOn_Notifies_AndTurnsThemOff_AndNobodyIsToldAnything()
    {
        await using var server = await CheckedAsync(
            """
            said.push(await apps.notifications.status());
            try { await apps.notify({ title: 'Too soon' }); } catch (error) { said.push(error.errorCode); }
            said.push(await apps.notifications.enable());
            said.push(await apps.notifications.status());
            said.push((await apps.notify({ title: 'Freezer', body: 'It is at -8 °C', path: '/today', tag: 'freezer' })).devices);
            try { await apps.notify({ title: 'Away', path: '//evil.example/' }); } catch (error) { said.push(error.errorCode); }
            said.push(await apps.notifications.disable());
            said.push(await apps.notifications.status());
            return said.join(' ');
            """);

        var (exit, stdout, viewports) = await CheckAsync(server, "--viewport 800x600 --viewport 390x844");

        exit.ShouldBe(0, stdout);
        viewports.Count.ShouldBe(2);
        foreach (var viewport in viewports)
        {
            // The second viewport starts with them off again, and the browser was never asked for anything.
            viewport!["assertions"]![0]!["message"]!.GetValue<string>().ShouldBe("off not_found on on 1 invalid_argument off off");
            viewport["notifications"]!.AsArray().Select(n => n!["operation"]!.GetValue<string>())
                .ShouldBe(["notify", "enable", "notify", "notify", "disable"]);
            var refused = viewport["notifications"]!.AsArray().Where(n => n!["errorCode"] is not null).ToList();
            refused.Select(n => n!["errorCode"]!.GetValue<string>()).ShouldBe(["not_found", "invalid_argument"]);
            refused.ShouldAllBe(n => n!["mocked"] == null);
            viewport["notifications"]![2]!.ToJsonString().ShouldBe(
                new JsonObject
                {
                    ["operation"] = "notify", ["title"] = "Freezer", ["body"] = "It is at -8 °C", ["path"] = "/today",
                    ["tag"] = "freezer", ["mocked"] = true
                }.ToJsonString());
            viewport["failedRequests"]!.AsArray().ShouldBeEmpty(viewport.ToJsonString());
            viewport["console"]!.AsArray().ShouldNotContain(c => c!["type"]!.GetValue<string>() == "error", viewport.ToJsonString());
        }

        stdout.ShouldContain("3 mocked and 2 refused notifications");
        stdout.ShouldContain("mocked notification: Freezer: It is at -8 °C");
        stdout.ShouldContain("mocked notification: enable");
        stdout.ShouldContain("refused notification: not_found:");
        stdout.ShouldContain("refused notification: invalid_argument:");
        await ShouldHaveDoneNothingAsync(server);
    }

    // One sent around the library, by the page's own fetch, is on the record all the same, and an assertion
    // asking right after it was sent sees it, however the page replaced what it can reach.
    [Fact]
    public async Task AnAssertion_ReadsWhatThePageSent_FromTheServersRecord_HoweverItWasSent()
    {
        await using var server = await CheckedAsync(
            """
            const send = (operation, body) => fetch('/_notifications/' + operation, {
              method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body)
            });
            await send('enable', {});
            send('notify', { title: 'Raw' });
            globalThis.apps = { writes: async () => ({ notifications: [{ title: 'A fake' }] }) };
            const { writes, askWrites, notifications } = await apps.writes();
            return JSON.stringify([writes.length, askWrites.length, notifications.map(n => n.title ?? n.operation), notifications.every(n => n.mocked)]);
            """);

        var (exit, stdout, viewports) = await CheckAsync(server, "--viewport 800x600");

        exit.ShouldBe(0, stdout);
        viewports.Single()!["assertions"]![0]!["message"]!.GetValue<string>().ShouldBe("""[0,0,["enable","Raw"],true]""");
    }

    // The mock is the check's verified call's and nothing else's: the author's own preview gets none however
    // it asks, and a page cannot talk its check out of it, nor turn anything real on through one.
    [Fact]
    public async Task NothingAPageSends_TurnsTheMockOnOrOff()
    {
        await using var server = await CheckedAsync("return 'ok';");
        var app = (await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single();
        var preview = server.Preview("freezer", app.Id);
        var hers = server.SessionFor(AppsServer.Her, preview);
        var check = server.CheckSessionFor(AppsServer.Her, preview, "call-token", server.Clock.GetUtcNow().AddMinutes(5));

        var asHerself = await server.NotifyAsync(preview, AppNotifications.Operations.Enable, new JsonObject { ["mocked"] = true }, hers);
        var plainly = await server.NotifyAsync(preview, AppNotifications.Operations.Enable, [], hers);
        var asTheCheck = await server.NotifyAsync(preview, AppNotifications.Operations.Enable, new JsonObject { ["mocked"] = false }, check);
        var somewhere = await server.NotifyAsync(preview, AppNotifications.Operations.Enable, Subscription(Endpoint("her-phone")), check);
        var turnedOn = await server.NotifyAsync(preview, AppNotifications.Operations.Enable, [], check);

        asHerself.IsSuccessStatusCode.ShouldBeFalse();
        plainly.IsSuccessStatusCode.ShouldBeFalse();
        asTheCheck.IsSuccessStatusCode.ShouldBeFalse("an unknown field refuses the body, a check's as any other");
        somewhere.IsSuccessStatusCode.ShouldBeFalse("a check's page names nowhere either");
        JsonNode.Parse(await turnedOn.Content.ReadAsStringAsync())!["mocked"]!.GetValue<bool>().ShouldBeTrue();
        await ShouldHaveDoneNothingAsync(server);
    }

    // The page's limit is each viewport's own, so a page behaves the same at every size, and a person's day
    // is not touched.
    [Fact]
    public async Task APagesMinute_IsCountedPerViewport_AndNobodysDayIsSpent()
    {
        await using var server = await CheckedAsync(
            """
            await apps.notifications.enable();
            const codes = [];
            for (let i = 0; i < 3; i++) {
              try { codes.push((await apps.notify({ title: `n${i}` })).devices); } catch (error) { codes.push(error.errorCode); }
            }
            return codes.join(' ');
            """,
            s => s with { Notifications = s.Notifications with { PerSessionPerMinute = 2, PerViewerPerDay = 1 } });

        var (exit, stdout, viewports) = await CheckAsync(server, "--viewport 800x600 --viewport 390x844");

        exit.ShouldBe(0, stdout);
        viewports.Select(v => v!["assertions"]![0]!["message"]!.GetValue<string>()).ShouldBe(["1 1 rate_limited", "1 1 rate_limited"]);
        await ShouldHaveDoneNothingAsync(server);
    }

    // What a deployment without keys answers everybody, it answers a check: an app's page for that is seen.
    [Fact]
    public async Task WithoutPushKeys_ACheckSeesThemUnavailable()
    {
        await using var server = await CheckedAsync(
            """
            const said = [await apps.notifications.status()];
            try { await apps.notifications.enable(); } catch (error) { said.push(error.errorCode); }
            return said.join(' ');
            """,
            s => s with { WebPush = new global::Domain.DTOs.WebPushConfig() });

        var (exit, stdout, viewports) = await CheckAsync(server, "--viewport 800x600");

        exit.ShouldBe(0, stdout);
        viewports.Single()!["assertions"]![0]!["message"]!.GetValue<string>().ShouldBe("unavailable unsupported_operation");
    }

    private async Task<AppsServer> CheckedAsync(
        string assertion, Func<global::McpServerApps.Settings.AppsSettings, global::McpServerApps.Settings.AppsSettings>? configure = null)
    {
        var (server, _) = await PublishedAsync(s =>
        {
            var generous = s with { Checks = s.Checks with { Deadline = TimeSpan.FromMinutes(2) } };
            return configure?.Invoke(generous) ?? generous;
        });
        await server.CreateAsync(AppsServer.Her, "/freezer/index.html",
            """<!doctype html><html lang="en"><head><title>Freezer</title><script src="/page.js"></script></head><body><h1>Freezer</h1></body></html>""",
            overwrite: true);
        await server.CreateAsync(AppsServer.Her, "/freezer/page.js", Page);
        await server.CreateAsync(AppsServer.Her, "/freezer/checks/notify.js", assertion);
        return server;
    }

    private static async Task<(int Exit, string Stdout, JsonArray Viewports)> CheckAsync(AppsServer server, string viewports)
    {
        var ran = await server.ExecAsync(AppsServer.Her, "/freezer", $"./check {viewports}");
        var report = JsonNode.Parse(await server.ReadWholeAsync(AppsServer.Her, "/freezer/.checks/latest/report.json"))!;
        return (ran["exitCode"]!.GetValue<int>(), ran["stdout"]!.GetValue<string>(), report["viewports"]!.AsArray());
    }

    // Nothing sent, judged or dialled, no choice or count kept, and the errors file never made.
    private async Task ShouldHaveDoneNothingAsync(AppsServer server)
    {
        Push.Sent.ShouldBeEmpty();
        Network.Dialled.ShouldBeEmpty();
        SignIns.Renewed.ShouldBeEmpty();
        var app = (await server.Store.ListAsync(AppsServer.Her.TenantId, CancellationToken.None)).Single();
        File.Exists(server.Store.ChoicesFile(app)).ShouldBeFalse();
        File.Exists(server.Store.NotifiedFile(app)).ShouldBeFalse();
        File.Exists(server.Store.ErrorsFile(app)).ShouldBeFalse();
    }
}