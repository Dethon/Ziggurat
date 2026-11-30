using System.Collections.Concurrent;
using System.Security.Cryptography;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Infrastructure.Clients.Accounts;
using Infrastructure.Clients.Push;
using McpServerApps.Serving;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// A built app's notifications as a page in a browser has them: the library's calls, which ask nothing of the
// browser's and name nothing. What is shown is WebChat's worker's to show (WebChatPushE2ETests).
public class AppsNotificationsInABrowserTests
{
    private const string LocalAppsDomain = "apps.localhost";

    // Every step a page takes: its requests about notifications, with what each carried, and anything it asks
    // of the browser's own prompt or push API, which is nothing.
    private const string Browser =
        """
        (() => {
          const steps = globalThis.steps = [];
          const asked = globalThis.fetch;
          globalThis.fetch = (address, options) => {
            if (String(address).startsWith('/_notifications/')) steps.push(`${String(address).slice('/_notifications/'.length)} ${options.body}`);
            return asked(address, options);
          };
          Notification.requestPermission = async () => { steps.push('PERMISSION'); return 'granted'; };
          PushManager.prototype.getSubscription = async () => { steps.push('SUBSCRIPTION'); return null; };
          PushManager.prototype.subscribe = async () => { steps.push('SUBSCRIBE'); throw new Error('never'); };
        })();
        """;

    private readonly RecordingPushSender _push = new();
    private readonly StandInWebChatDevices _phones = new();

    // Until WebChat's are on somewhere a page learns that, and where its link leads; then it turns its own on,
    // sends one and turns them off.
    [Fact]
    public async Task APage_LearnsWhatIsMissing_TurnsNotificationsOn_SendsOne_AndTurnsThemOff()
    {
        await using var app = await OpenAsync(
            """
            import { notifications, notify } from '/_app/apps.mjs';
            const said = text => { document.getElementById('said').textContent = text; };
            const act = (id, what) => document.getElementById(id).addEventListener('click', async () => {
              try { said(`${id}: ${JSON.stringify(await what())}`); }
              catch (error) { said(`${id}: ${error.name} ${error instanceof globalThis.apps.NotificationError} ${error.errorCode} ${error.retryable}`); }
            });
            act('status', () => notifications.status());
            act('enable', () => notifications.enable());
            act('disable', () => globalThis.apps.notifications.disable());
            act('notify', () => notify({ title: 'Freezer', body: 'It is at -8 °C', path: '/today', tag: 'freezer' }));
            said('ready');
            """);
        var page = app.Page;
        await Assertions.Expect(page.Locator("#said")).ToHaveTextAsync("ready");
        (await app.StepsAsync()).ShouldBeEmpty("nothing is asked as a page loads");

        await ClickAsync(page, "status", "\"off\"");
        await ClickAsync(page, "notify", "NotificationError true not_found false");
        await ClickAsync(page, "enable", "\"webchat\"");
        await ClickAsync(page, "status", "\"off\"");

        _phones.Add(AppsServer.Her, "https://push.example.org/her-phone", "accounts-session-1");
        await page.EvaluateAsync("steps.length = 0");
        await ClickAsync(page, "enable", "\"on\"");
        await ClickAsync(page, "status", "\"on\"");
        await ClickAsync(page, "notify", "{\"devices\":1}");
        await ClickAsync(page, "disable", "\"off\"");
        await ClickAsync(page, "status", "\"off\"");

        (await app.StepsAsync()).Where(step => !step.StartsWith("notify ", StringComparison.Ordinal))
            .ShouldBe(["enable {}", "status {}", "disable {}", "status {}"], "it names nothing and asks nothing of the browser's");
        var sent = _push.Sent.ShouldHaveSingleItem();
        sent.Endpoint.ShouldBe("https://push.example.org/her-phone");
        sent.Payload["url"]!.GetValue<string>().ShouldEndWith("/today");
        app.Violations.ShouldBeEmpty();
    }

    // Followed under the app's own worker, as any navigation of its is.
    [Fact]
    public async Task TheLinkToWebChat_LeavesTheAppForTheMainHost()
    {
        await using var app = await OpenAsync(
            """
            const link = Object.assign(document.createElement('a'), { id: 'webchat', href: apps.notifications.webChat, textContent: 'Open WebChat' });
            document.body.append(link);
            """);
        await app.Page.ReloadAsync();
        await app.Page.WaitForFunctionAsync("navigator.serviceWorker.controller !== null");
        await app.Page.RouteAsync($"{AppsServer.MainHost}/**", route => route.FulfillAsync(
            new RouteFulfillOptions { ContentType = "text/html", Body = "<title>WebChat</title>" }));

        await app.Page.ClickAsync("#webchat");

        await app.Page.WaitForURLAsync($"{AppsServer.MainHost}/");
        (await app.Page.TitleAsync()).ShouldBe("WebChat");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task WhereThereAreNone_StatusSaysSo_AndTurningThemOnIsRefused(bool preview, bool keys)
    {
        await using var app = await OpenAsync("globalThis.ready = true;", preview, keys);
        await app.Page.WaitForFunctionAsync("globalThis.ready");

        (await app.Page.EvaluateAsync<string>("apps.notifications.status()")).ShouldBe("unavailable");
        (await app.Page.EvaluateAsync<string>("apps.notifications.enable().catch(error => error.errorCode)"))
            .ShouldBe("unsupported_operation");

        (await app.StepsAsync()).ShouldBe(["status {}", "enable {}"]);
    }

    // A refused notification is in the app's errors as what it was, with nothing of what it would have said.
    [Fact]
    public async Task ARefusedNotification_IsReportedAsOne_WithNothingOfWhatItSaid()
    {
        await using var app = await OpenAsync("globalThis.ready = true;");
        await app.Page.WaitForFunctionAsync("globalThis.ready");

        await app.Page.EvaluateAsync("apps.notify({ title: 'secret-title', body: 'secret-body', tag: 'secret-tag' }).catch(() => {})");

        var errors = "";
        await Eventually.Until(async () => (errors = await app.ErrorsAsync()).Contains("\"notify\""), "the failed notification is reported");
        errors.ShouldContain("not_found");
        errors.ShouldNotContain("secret");
        errors.ShouldNotContain("\"rejection\"");
    }

    // What is shown is WebChat's, so an app's own worker takes no push, live or removed.
    [Theory]
    [InlineData("live")]
    [InlineData("preview")]
    [InlineData("removed")]
    public void AnAppsWorker_TakesNoPush(string which)
    {
        var worker = which switch
        {
            "live" => AppOriginFiles.Worker("v1"),
            "preview" => AppOriginFiles.Worker(null),
            _ => AppOriginFiles.RemovedWorker
        };

        string[] never = ["'push'", "notificationclick", "showNotification"];
        never.Where(worker.Contains).ShouldBeEmpty();
    }

    private static async Task ClickAsync(IPage page, string button, string answer)
    {
        await page.ClickAsync($"#{button}");
        await Assertions.Expect(page.Locator("#said")).ToHaveTextAsync($"{button}: {answer}");
    }

    private async Task<OpenApp> OpenAsync(string script, bool preview = false, bool keys = true)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var made = key.ExportParameters(true);
        var point = System.Buffers.Text.Base64Url.EncodeToString([0x04, .. made.Q.X!, .. made.Q.Y!]);
        var server = await AppsServer.StartAsync(
            s => s with
            {
                AppsDomain = LocalAppsDomain,
                WebPush = keys
                    ? new WebPushConfig
                    {
                        PublicKey = point, PrivateKey = System.Buffers.Text.Base64Url.EncodeToString(made.D!), Subject = "mailto:test@example.org"
                    }
                    : new WebPushConfig()
            },
            services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppSignIns>(sp => new StandInSignIns(sp.GetRequiredService<TimeProvider>())));
                services.Replace(ServiceDescriptor.Singleton<IPushMessageSender>(_push));
                services.Replace(ServiceDescriptor.Singleton<IPushSubscriptionStore>(_phones));
            });
        var id = AppsServer.IdIn(await server.AppAsync(AppsServer.Her, "freezer", "Freezer"));
        await server.CreateAsync(AppsServer.Her, "/freezer/index.html",
            """
            <!doctype html><html><head><script type="module" src="/main.js"></script></head><body><p id="said"></p>
            <button id="status">s</button><button id="enable">e</button><button id="disable">d</button><button id="notify">n</button></body></html>
            """);
        await server.CreateAsync(AppsServer.Her, "/freezer/main.js", script);
        await server.ExecAsync(AppsServer.Her, "/freezer", "./publish");
        var host = preview ? server.Preview("freezer", id) : server.Published("freezer", id);
        return await OpenApp.AtAsync(server, host, Browser);
    }

    private sealed class OpenApp : IAsyncDisposable
    {
        private readonly ConcurrentQueue<string> _violations = new();
        private IPlaywright _playwright = null!;
        private IBrowser _browser = null!;

        public required AppsServer Server { get; init; }
        public required string Origin { get; init; }
        public IPage Page { get; private set; } = null!;
        public IReadOnlyList<string> Violations => [.. _violations];

        public static async Task<OpenApp> AtAsync(AppsServer server, string host, string browser)
        {
            var app = new OpenApp { Server = server, Origin = $"http://{host}:{server.Settings.Listeners.Pages}" };
            app._playwright = await Playwright.CreateAsync();
            app._browser = await app._playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Headless = Environment.GetEnvironmentVariable("PLAYWRIGHT_HEADLESS") != "false"
            });
            var context = await app._browser.NewContextAsync();
            app.Page = await context.NewPageAsync();
            app.Page.Console += (_, message) =>
            {
                if (message.Text.Contains("Content Security Policy", StringComparison.Ordinal))
                {
                    app._violations.Enqueue(message.Text);
                }
            };
            await app.Page.AddInitScriptAsync(browser);
            var cdp = await context.NewCDPSessionAsync(app.Page);
            var set = await cdp.SendAsync("Network.setCookie", new Dictionary<string, object>
            {
                ["name"] = AppSessions.CookieName, ["value"] = server.SessionFor(AppsServer.Her, host), ["url"] = app.Origin + "/",
                ["path"] = "/", ["secure"] = true, ["httpOnly"] = true, ["sameSite"] = "Lax"
            });
            set!.Value.GetProperty("success").GetBoolean().ShouldBeTrue();
            await app.Page.GotoAsync(app.Origin + "/");
            await app.Page.EvaluateAsync("async () => { await navigator.serviceWorker.ready; }");
            return app;
        }

        public Task<string[]> StepsAsync() => Page.EvaluateAsync<string[]>("steps");

        public async Task<string> ErrorsAsync()
        {
            var read = await Server.CallAsync("fs_read", new Dictionary<string, object?> { ["path"] = "/freezer/errors" },
                AppsServer.TurnOf(AppsServer.Her));
            return read["content"]?.GetValue<string>() ?? "";
        }

        public async ValueTask DisposeAsync()
        {
            await _browser.DisposeAsync();
            _playwright.Dispose();
            await Server.DisposeAsync();
        }
    }
}