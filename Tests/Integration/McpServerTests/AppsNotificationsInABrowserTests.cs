using System.Security.Cryptography;
using System.Text.Json;
using Domain.Apps;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Infrastructure.Clients.Accounts;
using Infrastructure.Clients.Push;
using McpServerApps.Egress;
using McpServerApps.Serving;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// A built app's notifications as a browser has them: the library's calls from a page, and the app's own
// worker handling a real push (DevTools delivers it as a push service would). Full Chromium, since the
// headless shell answers every notification permission "denied". What a real push service makes of a
// subscription is stood in for at the browser's own API, since none can be reached from here.
public class AppsNotificationsInABrowserTests
{
    private const string LocalAppsDomain = "apps.localhost";

    // The browser's push API and permission prompt as a page finds them, each step kept in order beside
    // the page's own requests, so what came before what can be asserted.
    private const string Browser =
        """
        (() => {
          const steps = globalThis.steps = [];
          const asked = globalThis.fetch;
          globalThis.fetch = (address, options) => {
            if (String(address).startsWith('/_notifications/')) steps.push(String(address).slice('/_notifications/'.length));
            return asked(address, options);
          };
          let permission = 'default';
          Object.defineProperty(Notification, 'permission', { get: () => permission, set: value => { permission = value; }, configurable: true });
          Notification.requestPermission = async () => { steps.push('permission'); return permission = globalThis.answersPrompt ?? 'granted'; };
          let made = null;
          PushManager.prototype.getSubscription = async () => made;
          PushManager.prototype.subscribe = async options => {
            steps.push('subscribe');
            globalThis.subscribedWith = options;
            const keys = { p256dh: globalThis.point, auth: 'AAAAAAAAAAAAAAAAAAAAAA' };
            return made = {
              endpoint: 'https://push.example.org/this-browser',
              options: { applicationServerKey: options.applicationServerKey.buffer ?? options.applicationServerKey },
              toJSON: () => ({ endpoint: 'https://push.example.org/this-browser', keys }),
              unsubscribe: async () => { steps.push('unsubscribe'); made = null; return true; }
            };
          };
        })();
        """;

    private readonly RecordingPushSender _push = new();
    private readonly ArrangedNetwork _network = new();

    // Turned on by a tap alone, the server asked before the prompt; told; and turned off.
    [Fact]
    public async Task APage_TurnsNotificationsOnFromATap_SendsOne_AndTurnsThemOff()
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
        await page.EvaluateAsync("steps.length = 0");
        await ClickAsync(page, "enable", "\"on\"");
        (await app.StepsAsync()).ShouldBe(["prepare", "permission", "subscribe", "enable"]);
        (await page.EvaluateAsync<bool>("subscribedWith.userVisibleOnly")).ShouldBeTrue();
        (await page.EvaluateAsync<string>("btoa(String.fromCharCode(...new Uint8Array(subscribedWith.applicationServerKey)))"))
            .ShouldBe(Convert.ToBase64String(Convert.FromBase64String(Padded(app.Server.Settings.WebPush.PublicKey!))));
        await ClickAsync(page, "status", "\"on\"");
        await ClickAsync(page, "notify", "{\"devices\":1}");
        _push.Sent.ShouldHaveSingleItem().Endpoint.ShouldBe("https://push.example.org/this-browser");
        _push.Sent[0].Payload["path"]!.GetValue<string>().ShouldBe("/today");

        await page.EvaluateAsync("steps.length = 0");
        await ClickAsync(page, "disable", "\"off\"");
        (await app.StepsAsync()).ShouldBe(["status", "disable", "unsubscribe"]);
        await ClickAsync(page, "status", "\"off\"");
        app.Violations.ShouldBeEmpty();
    }

    // What the server refuses prompts nobody: on the preview, and in a deployment that sends none.
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task WhereThereAreNone_NobodyIsAsked_AndTheBrowserIsNotTouched(bool preview, bool keys)
    {
        await using var app = await OpenAsync("globalThis.ready = true;", preview, keys);
        await app.Page.WaitForFunctionAsync("globalThis.ready");

        (await app.Page.EvaluateAsync<string>("apps.notifications.status()")).ShouldBe("unavailable");
        (await app.Page.EvaluateAsync<string>("apps.notifications.enable().catch(error => error.errorCode)"))
            .ShouldBe("unsupported_operation");

        (await app.StepsAsync()).ShouldBe(["status", "prepare"]);
    }

    // What stands in the way on this device is said, each its own word.
    [Theory]
    [InlineData("Notification.permission = 'denied'", "blocked")]
    [InlineData("delete window.PushManager", "unavailable")]
    [InlineData("delete window.PushManager; Object.defineProperty(navigator, 'userAgent', { value: 'Mozilla/5.0 (iPhone; CPU iPhone OS 18_0)' })", "install")]
    public async Task Status_SaysWhatStandsInTheWay(string arranged, string expected)
    {
        await using var app = await OpenAsync("globalThis.ready = true;");
        await app.Page.WaitForFunctionAsync("globalThis.ready");
        await app.Page.EvaluateAsync(arranged);

        (await app.Page.EvaluateAsync<string>("apps.notifications.status()")).ShouldBe(expected);
        (await app.Page.EvaluateAsync<string>("apps.notifications.enable()")).ShouldBe(expected);

        (await app.StepsAsync()).ShouldNotContain("permission");
        (await app.StepsAsync()).ShouldNotContain("subscribe");
    }

    [Theory]
    [InlineData("denied", "blocked")]
    [InlineData("default", "off")]
    public async Task APromptTurnedDown_LeavesThemOff_AndNothingIsSubscribed(string answer, string expected)
    {
        await using var app = await OpenAsync("globalThis.ready = true;");
        await app.Page.WaitForFunctionAsync("globalThis.ready");
        await app.Page.EvaluateAsync($"globalThis.answersPrompt = '{answer}'");

        (await app.Page.EvaluateAsync<string>("apps.notifications.enable()")).ShouldBe(expected);

        (await app.StepsAsync()).ShouldBe(["prepare", "permission"]);
    }

    // A browser subscribed with keys the deployment no longer has is subscribed afresh: the push service
    // would refuse the new keys on the old subscription.
    [Fact]
    public async Task ASubscriptionMadeWithOtherKeys_IsMadeAgain()
    {
        await using var app = await OpenAsync("globalThis.ready = true;");
        await app.Page.WaitForFunctionAsync("globalThis.ready");
        await app.Page.EvaluateAsync(
            "PushManager.prototype.subscribe({ applicationServerKey: new Uint8Array(65).fill(4) }).then(() => { steps.length = 0; })");

        (await app.Page.EvaluateAsync<string>("apps.notifications.enable()")).ShouldBe("on");

        (await app.StepsAsync()).ShouldBe(["prepare", "permission", "unsubscribe", "subscribe", "enable"]);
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

    // The app's own worker shows a push with the app's icon and the app's words, a later one about the same
    // subject in its place, and leads only to its own origin, whatever it was sent.
    [Fact]
    public async Task APush_IsShownAsTheApps_ReplacedByItsTag_AndLeadsOnlyToTheAppsOrigin()
    {
        await using var app = await OpenAsync("globalThis.ready = true;");
        await app.ListenForPushesAsync();

        await app.DeliverAsync(new { title = "Freezer", body = "It is at -8 °C", path = "/today", tag = "freezer" });
        await app.DeliverAsync(new { title = "Freezer", body = "It is at -4 °C", path = "/now?d=1", tag = "freezer" });
        await app.DeliverAsync(new { title = "Elsewhere", path = "//evil.example/" });
        await app.DeliverAsync(new { title = "Backslash", path = "/\\evil.example/" });
        await app.DeliverAsync(new { title = "Absolute", path = "https://evil.example/" });
        await app.DeliverAsync("not an object");

        var shown = await app.ShownOnceAsync(displayed: 5, all => all.Count == 4 && all.All(n => n.GetProperty("body").GetString() != "It is at -8 °C"));
        var freezer = shown.Single(n => n.GetProperty("title").GetString() == "Freezer");
        freezer.GetProperty("body").GetString().ShouldBe("It is at -4 °C");
        freezer.GetProperty("icon").GetString().ShouldBe($"{app.Origin}{AppOriginFiles.IconPath}");
        freezer.GetProperty("url").GetString().ShouldBe($"{app.Origin}/now?d=1");
        shown.Where(n => n.GetProperty("title").GetString() != "Freezer")
            .ShouldAllBe(n => n.GetProperty("url").GetString() == $"{app.Origin}/");
    }

    // A tap cannot be made here, so the worker's own handler is run with one: an open window of the app is
    // brought forward and moved to where the notification leads, and with none open one is opened.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATap_MovesTheAppsOpenWindow_OrOpensOne(bool open)
    {
        await using var app = await OpenAsync("globalThis.ready = true;");
        await app.Page.WaitForFunctionAsync("globalThis.ready");
        var worker = await app.Page.EvaluateAsync<string>($"fetch('{AppOriginFiles.WorkerPath}').then(r => r.text())");

        var happened = await app.Page.EvaluateAsync<string[]>(
            """
            async ([source, open]) => {
              const happened = [];
              const handlers = {};
              const window = { url: location.origin + '/old', focus: async () => { happened.push('focus'); return window; },
                               navigate: async url => { happened.push(`navigate ${new URL(url).pathname}`); return window; } };
              const self = {
                location, addEventListener: (type, handler) => { handlers[type] = handler; }, registration: {},
                clients: { matchAll: async () => open ? [window] : [], openWindow: async url => { happened.push(`open ${new URL(url).pathname}`); } }
              };
              new Function('self', 'caches', 'clients', source)(self, {}, self.clients);
              const waits = [];
              handlers.notificationclick({
                notification: { close: () => happened.push('close'), data: { url: location.origin + '/now' } },
                waitUntil: promise => waits.push(promise)
              });
              await Promise.all(waits);
              return happened;
            }
            """, new object[] { worker, open });

        happened.ShouldBe(open ? ["close", "focus", "navigate /now"] : ["close", "open /now"]);
    }

    [Fact]
    public void ARemovedAppsWorker_ShowsNothing() => AppOriginFiles.RemovedWorker.ShouldNotContain("showNotification");

    private static async Task ClickAsync(IPage page, string button, string answer)
    {
        await page.ClickAsync($"#{button}");
        await Assertions.Expect(page.Locator("#said")).ToHaveTextAsync($"{button}: {answer}");
    }

    private static string Padded(string base64Url) =>
        base64Url.Replace('-', '+').Replace('_', '/').PadRight((base64Url.Length + 3) / 4 * 4, '=');

    private async Task<OpenApp> OpenAsync(string script, bool preview = false, bool keys = true)
    {
        _network.Answer("push.example.org", System.Net.IPAddress.Parse("93.184.215.14"));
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
                services.Replace(ServiceDescriptor.Singleton<IEgressNetwork>(_network));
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
        return await OpenApp.AtAsync(server, host, $"globalThis.point = '{point}';" + Browser);
    }

    private sealed class OpenApp : IAsyncDisposable
    {
        private readonly List<string> _violations = [];
        private IPlaywright _playwright = null!;
        private IBrowser _browser = null!;
        private ICDPSession? _cdp;
        private int _displayed;
        private string _registration = "";

        public required AppsServer Server { get; init; }
        public required string Origin { get; init; }
        public IPage Page { get; private set; } = null!;
        public IReadOnlyList<string> Violations => _violations;

        public static async Task<OpenApp> AtAsync(AppsServer server, string host, string browser)
        {
            var app = new OpenApp { Server = server, Origin = $"http://{host}:{server.Settings.Listeners.Pages}" };
            app._playwright = await Playwright.CreateAsync();
            app._browser = await app._playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Channel = "chromium", Headless = Environment.GetEnvironmentVariable("PLAYWRIGHT_HEADLESS") != "false"
            });
            var context = await app._browser.NewContextAsync();
            await context.GrantPermissionsAsync(["notifications"]);
            app.Page = await context.NewPageAsync();
            app.Page.Console += (_, message) =>
            {
                if (message.Text.Contains("Content Security Policy", StringComparison.Ordinal))
                {
                    app._violations.Add(message.Text);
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

        public async Task ListenForPushesAsync()
        {
            _cdp = await Page.Context.NewCDPSessionAsync(Page);
            var registration = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _cdp.Event("ServiceWorker.workerRegistrationUpdated").OnEvent += (_, update) =>
            {
                var live = update?.GetProperty("registrations").EnumerateArray()
                    .FirstOrDefault(r => r.GetProperty("scopeURL").GetString()!.StartsWith(Origin) && !r.GetProperty("isDeleted").GetBoolean());
                if (live is { ValueKind: JsonValueKind.Object } found)
                {
                    registration.TrySetResult(found.GetProperty("registrationId").GetString()!);
                }
            };
            await _cdp.SendAsync("ServiceWorker.enable");
            _registration = await registration.Task.WaitAsync(TimeSpan.FromSeconds(30));
            _cdp.Event("BackgroundService.backgroundServiceEventReceived").OnEvent += (_, update) =>
            {
                var name = update?.GetProperty("backgroundServiceEvent").GetProperty("eventName").GetString();
                if (name == "Notification displayed")
                {
                    Interlocked.Increment(ref _displayed);
                }
            };
            await _cdp.SendAsync("BackgroundService.startObserving", new Dictionary<string, object> { ["service"] = "notifications" });
            await _cdp.SendAsync("BackgroundService.setRecording",
                new Dictionary<string, object> { ["service"] = "notifications", ["shouldRecord"] = true });
        }

        public Task DeliverAsync(object payload) => _cdp!.SendAsync("ServiceWorker.deliverPushMessage", new Dictionary<string, object>
        {
            ["origin"] = Origin, ["registrationId"] = _registration,
            ["data"] = payload as string ?? JsonSerializer.Serialize(payload)
        });

        // Read only once the browser has said it displayed that many: a read while one is being shown can lose
        // it, kept and not yet displayed, for good.
        public async Task<IReadOnlyList<JsonElement>> ShownOnceAsync(int displayed, Func<IReadOnlyList<JsonElement>, bool> settled)
        {
            await Eventually.Until(() => Volatile.Read(ref _displayed) >= displayed, $"{displayed} notifications to be displayed");
            IReadOnlyList<JsonElement> shown = [];
            await Eventually.Until(async () =>
            {
                var json = await Page.EvaluateAsync<string>(
                    """
                    async () => JSON.stringify((await (await navigator.serviceWorker.ready).getNotifications())
                      .map(n => ({ title: n.title, body: n.body, tag: n.tag, icon: n.icon, url: n.data?.url })))
                    """);
                shown = [.. JsonDocument.Parse(json).RootElement.EnumerateArray()];
                return settled(shown);
            }, "the worker's notifications to settle");
            return shown;
        }

        public async ValueTask DisposeAsync()
        {
            await _browser.DisposeAsync();
            _playwright.Dispose();
            await Server.DisposeAsync();
        }
    }
}