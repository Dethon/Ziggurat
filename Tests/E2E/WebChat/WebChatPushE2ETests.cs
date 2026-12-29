using System.Text.Json;
using Domain.Apps;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.WebChat;

// The installed app's own worker handling a real push (DevTools delivers it as a push service would):
// a finished reply's notification shows what it said and leads to its conversation, one notification
// per conversation, and none on a page already showing the space. The tap itself cannot be made here;
// it navigates to the notification's url, which WebChatTopicManagementE2ETests opens as an address.
[Collection(WebChatE2ECollections.Page)]
[Trait("Category", "E2E")]
public class WebChatPushE2ETests(WebChatE2EFixture fixture)
{
    // A finished reply's notification says what it said and leads to its conversation, one per conversation.
    // A page showing the space shows the reply or the approval card already, so the worker stays quiet there
    // however the address is spelled (a trailing slash; the front page for /default): that push names a
    // conversation of its own, or the elsewhere ones that follow would replace it and hide that it showed.
    // A built app's notification (the apps server's AppNotification.Pushed), on WebChat's own page: shown all
    // the same, as the server titled and tagged it, so a later one of its subject replaces it alone and a
    // conversation's stays. It leads to the app.
    [SkippableFact]
    public async Task AFinishedRepliesPush_ShowsWhatItSaid_OnePerConversation_NoneForTheSpaceOnScreen_AnAppsBesideIt_AndGoesOnceItsConversationIsRead()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        await using var app = await PushedApp.OpenAsync(fixture);
        string pushed(string body) => new AppNotification("Cold again", body, "/today", "topic:topic 7")
            .Pushed("abc123", "Freezer", "https://freezer-abc123.apps.example/");

        await app.DeliverAsync(JsonSerializer.Serialize(new
        {
            title = "Apartment search",
            body = "Quiet here",
            url = new Uri(app.Page.Url).AbsolutePath + "/",
            spaceSlug = "default",
            agentId = "jonas",
            topicId = "topic 8"
        }));
        // Addressed to a space this page is not on, or the worker stays quiet as it should.
        await app.DeliverAsync("Two flats fit", "/elsewhere");
        await app.DeliverAsync("Three flats fit your budget", "/elsewhere");
        // A reply in a side chat opened beside that conversation is told apart, and leads into it.
        await app.DeliverAsync("Parking is extra", "/elsewhere", side: "side 9");
        await app.DeliverAsync(pushed("It is at -8 °C"));
        await app.DeliverAsync(pushed("It is at -4 °C"));

        var shown = await app.ShownAsync();
        shown.Count.ShouldBe(3);
        var reply = shown.Single(n => n.GetProperty("tag").GetString() == "topic:topic 7");
        reply.GetProperty("title").GetString().ShouldBe("Apartment search");
        reply.GetProperty("body").GetString().ShouldBe("Three flats fit your budget");
        reply.GetProperty("url").GetString().ShouldBe("/elsewhere?agent=jonas&topic=topic%207");
        shown.Single(n => n.GetProperty("tag").GetString() == "topic:side 9").GetProperty("url").GetString()
            .ShouldBe("/elsewhere?agent=jonas&topic=topic%207&side=side%209");
        var apps = shown.Single(n => n.GetProperty("tag").GetString() == "app:abc123:topic:topic 7");
        apps.GetProperty("title").GetString().ShouldBe("App · Freezer: Cold again");
        apps.GetProperty("body").GetString().ShouldBe("It is at -4 °C");
        apps.GetProperty("url").GetString().ShouldBe("https://freezer-abc123.apps.example/today");

        await ANotificationGoesOnceItsConversationIsReadAsync(app);
    }

    // The worker's own script as a document, for the cases that run its handlers with stand-ins: they ask
    // nothing of the app.
    private async Task<IPage> OnTheWorkersScriptAsync()
    {
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await page.GotoAsync(new Uri(new Uri(fixture.WebChatUrl!), "/push-handler.js").ToString());
        return page;
    }

    // A tap cannot be made here, so the worker's own handler is run with one: an app's opens a window of its
    // own and leaves WebChat's be, and WebChat's own still moves the window that is open. A login or a page handed
    // over, and an account's page, are windows on the same address that are no window of WebChat's: a handoff opens
    // once, so one moved away from is lost.
    [SkippableFact]
    public async Task ATap_OpensAnAppInAWindowOfItsOwn_AndMovesOnlyAWindowOfWebChats()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var page = await OnTheWorkersScriptAsync();

        (await tapAsync(new { url = "https://freezer-abc123.apps.example/today", app = (string?)"abc123" }, "/"))
            .ShouldBe(["close", "open https://freezer-abc123.apps.example/today"]);
        (await tapAsync(new { url = "/elsewhere", app = (string?)null }, "/browse/handoff/h1", "/accounts/account", "/kitchen"))
            .ShouldBe(["close", "navigate /kitchen to /elsewhere"]);
        (await tapAsync(new { url = "/elsewhere", app = (string?)null }, "/browse/handoff/h1", "/accounts/account"))
            .ShouldBe(["close", "open /elsewhere"]);

        Task<string[]> tapAsync(object data, params string[] open) => page.EvaluateAsync<string[]>(
            """
            async ({ data, open }) => {
              const happened = [], handlers = {}, waits = [];
              const windows = open.map(path => {
                const window = { url: new URL(path, location.href).href, focus: async () => window,
                                 navigate: async url => { happened.push(`navigate ${path} to ${url}`); return window; } };
                return window;
              });
              const self = {
                location, registration: {}, addEventListener: (type, handler) => { handlers[type] = handler; },
                clients: { matchAll: async () => windows, openWindow: async url => { happened.push(`open ${url}`); } }
              };
              new Function('self', await (await fetch('/push-handler.js')).text())(self);
              handlers.notificationclick({
                notification: { close: () => happened.push('close'), data }, waitUntil: promise => waits.push(promise)
              });
              await Promise.all(waits);
              return happened;
            }
            """,
            new { data, open });
    }

    // An alarm is told of again for as long as it rings: each takes the place of the one before, and sounds. A page
    // of WebChat's on screen rings it already, whatever space it shows, and the worker stays quiet; a login handed
    // over, or a page behind another window, rings nothing.
    [SkippableFact]
    public async Task AnAlertsPush_IsOneNotificationThatSoundsAgain_AndNoneOnAnyPageOfWebChatsOnScreen()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var page = await OnTheWorkersScriptAsync();

        (await pushedAsync("visible", "/garden")).ShouldBeEmpty();
        (await pushedAsync("hidden", "/garden")).ShouldBe(["Alarm: Glucose is low, alert:a1, again"]);
        (await pushedAsync("visible", "/browse/handoff/h1")).ShouldBe(["Alarm: Glucose is low, alert:a1, again"]);

        Task<string[]> pushedAsync(string visibility, string path) => page.EvaluateAsync<string[]>(
            """
            async ({ visibility, path }) => {
              const shown = [], handlers = {}, waits = [];
              const self = {
                location, addEventListener: (type, handler) => { handlers[type] = handler; },
                clients: { matchAll: async () => [{ url: new URL(path, location.href).href, visibilityState: visibility }] },
                registration: { showNotification: async (title, options) =>
                  { shown.push(`${title}: ${options.body}, ${options.tag}, ${options.renotify ? 'again' : 'once'}`); } }
              };
              new Function('self', await (await fetch('/push-handler.js')).text())(self);
              const data = { title: 'Alarm', body: 'Glucose is low', url: '/', spaceSlug: null, alertId: 'a1' };
              handlers.push({ data: { json: () => data }, waitUntil: promise => waits.push(promise) });
              await Promise.all(waits);
              return shown;
            }
            """,
            new { visibility, path });
    }

    // A notification stayed in the tray after its conversation was read, to be swiped away by hand. A
    // finished reply's goes when the hub says its conversation is read, here by the person's other device
    // opening it; an ask's waits for its answer through that, and goes like any when its conversation is
    // on screen, opened or come back to. One of a conversation this page holds nothing of stays
    // throughout, and a page nobody is looking at takes none.
    private static async Task ANotificationGoesOnceItsConversationIsReadAsync(PushedApp app)
    {
        var page = app.Page;
        var tag = Guid.NewGuid().ToString("N")[..4];

        // A conversation, left for a new one. The other device opens it by its address: the stack's page
        // of the list is one row, so a list read again speaks of the newest conversation the person may
        // see and of no other.
        await WebChatE2ETests.SelectAgentAsync(page);
        await QueueE2E.SendAsync(page, $"Jam {tag}: answer in one short sentence.");
        await WebChatConversationE2ETests.WaitForTurnKeptAsync(page, QueueE2E.UserMessage(page, $"Jam {tag}"));
        var slug = await page.EvaluateAsync<string>("() => location.pathname.split('/').filter(Boolean)[0] || 'default'");
        var read = await (await page.WaitForFunctionAsync($"() => sessionStorage.getItem('openTopic:{slug}')"))
            .JsonValueAsync<string>();
        var agentId = await page.Locator(".agent-seg.on:visible").First.GetAttributeAsync("data-agent-id");
        var address = $"{new Uri(page.Url).GetLeftPart(UriPartial.Authority)}/{slug}"
                      + $"?agent={Uri.EscapeDataString(agentId!)}&topic={Uri.EscapeDataString(read)}";
        await WebChatE2ETests.ClickThroughApprovalsAsync(page, page.Locator(".hearth-new:visible"));
        await Assertions.Expect(QueueE2E.UserMessage(page, $"Jam {tag}"))
            .ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
        // What each pass took is read off the pass, never off the tray, which the case above found
        // forgetting one when it is asked sooner and again.
        await app.DeliverAsync(Told(Unheld, reply: true));
        await app.DeliverAsync(Told(read, reply: true));
        var seen = await app.ClosesAsync();
        await app.OpenElsewhereAsync(address);
        await app.ClosedAsync(seen, read, repliesOnly: true, took: true);

        // Passed over, and still there for the opening to take.
        await app.DeliverAsync(Told(read, reply: false));
        seen = await app.ClosesAsync();
        await app.OpenElsewhereAsync(address);
        await app.ClosedAsync(seen, read, repliesOnly: true, took: false);
        seen = await app.ClosesAsync();
        await QueueE2E.OpenTopicPastTheOverlayAsync(page, $"Jam {tag}");
        await app.ClosedAsync(seen, read, repliesOnly: false, took: true);

        // A phone woken on the conversation it slept on: nothing is opened, and the page is seen again.
        await app.DeliverAsync(Told(read, reply: false));
        seen = await app.ClosesAsync();
        await app.SeenAgainAsync();
        await app.ClosedAsync(seen, read, repliesOnly: false, took: true);

        // The one no pass named, which is there to the end: asked for from a page nobody is looking at it
        // stays, and it goes the moment the page is looked at. Asked of the page itself, since the app
        // never asks for a conversation it holds nothing of.
        await app.ClosesAsync();
        var hiddenThenSeen = await page.EvaluateAsync<int[]>(
            """
            async topic => {
              Object.defineProperty(document, 'visibilityState', { get: () => 'hidden', configurable: true });
              let hidden;
              try { hidden = await window.pushNotifications.closeFor([topic], false); }
              finally { delete document.visibilityState; }
              return [hidden, await window.pushNotifications.closeFor([topic], false)];
            }
            """, Unheld);
        hiddenThenSeen.ShouldBe([0, 1], await app.TraceAsync());
    }

    private const string Unheld = "topic 7";

    // Addressed to a space the page is not on, or the worker stays quiet as it should.
    private static string Told(string topicId, bool reply) =>
        JsonSerializer.Serialize(new
        {
            title = "Apartment search",
            body = "Two flats fit",
            url = "/elsewhere",
            spaceSlug = "default",
            agentId = "jonas",
            topicId,
            reply
        });

    private sealed class PushedApp : IAsyncDisposable
    {
        private readonly IPlaywright _playwright;
        private readonly IBrowser _browser;
        private readonly IPage _elsewhere;
        private readonly ICDPSession _cdp;
        private readonly string _origin;
        private readonly string _registrationId;
        private int _delivered;
        private int _handled;

        private PushedApp(IPlaywright playwright, IBrowser browser, IPage page, IPage elsewhere, ICDPSession cdp,
            string origin, string registrationId)
        {
            cdp.Event("BackgroundService.backgroundServiceEventReceived").OnEvent += (_, heard) =>
            {
                if (heard?.GetProperty("backgroundServiceEvent").GetProperty("eventName").GetString() == "Push event completed")
                {
                    Interlocked.Increment(ref _handled);
                }
            };
            _playwright = playwright;
            _browser = browser;
            Page = page;
            _elsewhere = elsewhere;
            _cdp = cdp;
            _origin = origin;
            _registrationId = registrationId;
        }

        public IPage Page { get; }

        // The person's other device: the page the fixture signed in, whose session this app's was taken
        // from. Opening a conversation there by its address reads it, and the hub tells this one.
        public async Task OpenElsewhereAsync(string address)
        {
            await WebChatE2ETests.GotoWebChatAsync(_elsewhere, address);
            await WebChatE2ETests.AppOnScreenAsync(_elsewhere);
        }

        // The suite's shared browser is Chromium's headless shell, which answers every notification
        // permission "denied"; the full build in its new headless mode shows them. The person's
        // session is carried over from a page the fixture signed in.
        public static async Task<PushedApp> OpenAsync(WebChatE2EFixture fixture)
        {
            var signedIn = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
            var cookies = await signedIn.Context.CookiesAsync();
            var playwright = await Playwright.CreateAsync();
            var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Channel = "chromium",
                Headless = Environment.GetEnvironmentVariable("PLAYWRIGHT_HEADLESS") != "false"
            });
            var context = await browser.NewContextAsync(new BrowserNewContextOptions { IgnoreHTTPSErrors = true });
            await context.AddCookiesAsync(cookies.Select(c => new Cookie
            {
                Name = c.Name, Value = c.Value, Domain = c.Domain, Path = c.Path, Expires = c.Expires,
                HttpOnly = c.HttpOnly, Secure = c.Secure, SameSite = c.SameSite
            }));
            await context.GrantPermissionsAsync(["notifications"]);

            // The page says nothing as it takes a notification away, so each pass of its taking is written
            // down as it starts and as it ends, with how many it took, and a case waits for the pass its own
            // step caused. Wrapped as the page's script defines it: the runtime keeps the function it first
            // found under a name. Each listing of the tray is written down too, for a failure to be read by.
            await context.AddInitScriptAsync(
                """
                window.closePasses = [];
                window.listings = [];
                const list = ServiceWorkerRegistration.prototype.getNotifications;
                ServiceWorkerRegistration.prototype.getNotifications = async function (...args) {
                  const at = window.listings.push({ asked: performance.now() | 0 }) - 1;
                  const shown = await list.apply(this, args);
                  window.listings[at].tags = shown.map(n => n.tag.slice(6, 12) + (n.data?.reply ? 'R' : 'A'));
                  window.listings[at].answered = performance.now() | 0;
                  return shown;
                };
                let notifications;
                Object.defineProperty(window, 'pushNotifications', {
                  configurable: true,
                  get: () => notifications,
                  set: defined => {
                    const real = defined.closeFor.bind(defined);
                    defined.closeFor = async (topicIds, repliesOnly) => {
                      const pass = { topicIds, repliesOnly, done: false, started: performance.now() | 0 };
                      window.closePasses.push(pass);
                      try { return pass.closed = await real(topicIds, repliesOnly); } finally { pass.done = true; pass.ended = performance.now() | 0; }
                    };
                    notifications = defined;
                  }
                });
                """);
            var page = await context.NewPageAsync();
            await WebChatE2ETests.GotoWebChatAsync(page, fixture.WebChatUrl);

            // Settled on its space's page: the first load moves a removed or unnamed space to the
            // household's first, and the quiet check reads the page's address.
            await Assertions.Expect(page.Locator("textarea.chat-input"))
                .ToBeEnabledAsync(new LocatorAssertionsToBeEnabledOptions { Timeout = 60_000 });
            var origin = new Uri(page.Url).GetLeftPart(UriPartial.Authority);
            await page.EvaluateAsync("async () => { await navigator.serviceWorker.ready; }");
            await KeepWhatTheWorkerShowsAsync(browser, origin);

            var cdp = await context.NewCDPSessionAsync(page);
            var registration = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            cdp.Event("ServiceWorker.workerRegistrationUpdated").OnEvent += (_, update) =>
            {
                var live = update?.GetProperty("registrations").EnumerateArray()
                    .FirstOrDefault(r => r.GetProperty("scopeURL").GetString()!.StartsWith(origin)
                                         && !r.GetProperty("isDeleted").GetBoolean());
                if (live is { ValueKind: JsonValueKind.Object } found)
                {
                    registration.TrySetResult(found.GetProperty("registrationId").GetString()!);
                }
            };
            await cdp.SendAsync("ServiceWorker.enable");
            var registrationId = await registration.Task.WaitAsync(TimeSpan.FromSeconds(30));

            var app = new PushedApp(playwright, browser, page, signedIn, cdp, origin, registrationId);
            await cdp.SendAsync("BackgroundService.setRecording",
                new Dictionary<string, object> { ["shouldRecord"] = true, ["service"] = "pushMessaging" });
            await cdp.SendAsync("BackgroundService.startObserving",
                new Dictionary<string, object> { ["service"] = "pushMessaging" });
            return app;
        }

        // Desktop Chromium drops a notification nobody touched some 25 s after showing it, where a phone's tray
        // keeps it: a case on a loaded machine outlived the one it still had to ask for. The worker is told to
        // show each as one that stays, over the protocol, since this binding hands no worker to a test.
        private static async Task KeepWhatTheWorkerShowsAsync(IBrowser browser, string origin)
        {
            var cdp = await browser.NewBrowserCDPSessionAsync();
            var targets = (await cdp.SendAsync("Target.getTargets"))!.Value.GetProperty("targetInfos").EnumerateArray();
            var worker = targets.Single(t => t.GetProperty("type").GetString() == "service_worker"
                                             && t.GetProperty("url").GetString()!.StartsWith(origin));
            var answered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            cdp.Event("Target.receivedMessageFromTarget").OnEvent += (_, heard) =>
            {
                // The worker's own events come on the same line; only the answer carries the call's id.
                var message = heard!.Value.GetProperty("message").GetString()!;
                if (JsonDocument.Parse(message).RootElement.TryGetProperty("id", out JsonElement _))
                {
                    answered.TrySetResult(message);
                }
            };
            var session = (await cdp.SendAsync("Target.attachToTarget", new Dictionary<string, object>
            {
                ["targetId"] = worker.GetProperty("targetId").GetString()!,
                ["flatten"] = false
            }))!.Value.GetProperty("sessionId").GetString()!;
            await cdp.SendAsync("Target.sendMessageToTarget", new Dictionary<string, object>
            {
                ["sessionId"] = session,
                ["message"] = JsonSerializer.Serialize(new
                {
                    id = 1,
                    method = "Runtime.evaluate",
                    @params = new
                    {
                        expression = """
                                     (() => {
                                       const show = ServiceWorkerRegistration.prototype.showNotification;
                                       ServiceWorkerRegistration.prototype.showNotification = function (title, options) {
                                         return show.call(this, title, { ...options, requireInteraction: true });
                                       };
                                       return 'kept';
                                     })()
                                     """
                    }
                })
            });
            (await answered.Task.WaitAsync(TimeSpan.FromSeconds(30))).ShouldContain("kept");
        }

        public Task DeliverAsync(string body, string url, string? side = null) =>
            DeliverAsync(JsonSerializer.Serialize(new
            {
                title = "Apartment search",
                body,
                url,
                spaceSlug = "default",
                agentId = "jonas",
                topicId = "topic 7",
                sideTopicId = side
            }));

        // One after the worker has handled the last, as pushes come seconds apart: two handed over at once are
        // handled side by side, and the earlier one's notification, shown last, once replaced the later one.
        public async Task DeliverAsync(string payload)
        {
            await Eventually.Until(() => Volatile.Read(ref _handled) == _delivered, "the worker to handle the last push");
            await _cdp.SendAsync("ServiceWorker.deliverPushMessage", new Dictionary<string, object>
            {
                ["origin"] = _origin,
                ["registrationId"] = _registrationId,
                ["data"] = payload
            });
            _delivered++;
        }

        // Asked once, and only after the worker has handled every push: asked sooner and again, Chromium
        // now and then forgot one it had just shown (its own log had it displayed, and 3 of 80 rounds
        // beside busy cores never listed it).
        public async Task<IReadOnlyList<JsonElement>> ShownAsync()
        {
            await Eventually.Until(() => Volatile.Read(ref _handled) == _delivered, "the worker to handle every push");
            var json = await Page.EvaluateAsync<string>(
                """
                async () => {
                    const registration = await navigator.serviceWorker.ready;
                    const shown = await registration.getNotifications();
                    return JSON.stringify(shown.map(n => ({ title: n.title, body: n.body, tag: n.tag, url: n.data?.url })));
                }
                """);
            return [.. JsonDocument.Parse(json).RootElement.EnumerateArray()];
        }

        // What a tab come back to, or a phone's app brought to the front, tells the page.
        public Task SeenAgainAsync() => Page.EvaluateAsync("() => { window.dispatchEvent(new Event('pageshow')); }");

        // How many passes have started, asked once every push is handled: a pass counted from here on read
        // the tray with each of them in it.
        public async Task<int> ClosesAsync()
        {
            await Eventually.Until(() => Volatile.Read(ref _handled) == _delivered, "the worker to handle every push");
            return await Page.EvaluateAsync<int>("() => window.closePasses.length");
        }

        // A pass counted from seen on, over this conversation, that took its notification or passed it
        // over. One that never comes says what the page did instead.
        public async Task ClosedAsync(int seen, string topicId, bool repliesOnly, bool took)
        {
            try
            {
                await Page.WaitForFunctionAsync(
                    """
                    ([seen, topicId, repliesOnly, took]) => window.closePasses.slice(seen).some(p =>
                        p.done && p.repliesOnly === repliesOnly && p.topicIds.includes(topicId) && (p.closed > 0) === took)
                    """,
                    new object[] { seen, topicId, repliesOnly, took },
                    new PageWaitForFunctionOptions { Timeout = 120_000 });
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException(
                    $"No pass {(took ? "took" : "passed over")} {(repliesOnly ? "the reply" : "whatever was shown")} of {topicId} after the first {seen}.\n{await TraceAsync()}", ex);
            }
        }

        // Every pass and every listing of the tray the page asked for, with the page's clock, and its rows.
        public async Task<string> TraceAsync()
        {
            var passes = await Page.EvaluateAsync<string>("() => JSON.stringify(window.closePasses)");
            var listings = await Page.EvaluateAsync<string>("() => JSON.stringify(window.listings)");
            var now = await Page.EvaluateAsync<int>("() => performance.now() | 0");
            var rows = await Page.Locator(".topic-item").EvaluateAllAsync<string[]>(
                "rows => rows.map(r => `${r.className}: ${r.querySelector('.topic-name')?.innerText}`)");
            return $"--- passes ---\n{passes}\n--- listings ---\n{listings}\n--- at {now} ms, the rows listed ---\n{string.Join("\n", rows)}";
        }

        public async ValueTask DisposeAsync()
        {
            await _browser.DisposeAsync();
            _playwright.Dispose();
        }
    }
}