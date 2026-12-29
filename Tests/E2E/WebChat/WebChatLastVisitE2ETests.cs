using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.WebChatConversationE2ETests;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// The app opened again: the screen the person left is painted before the runtime is up, and the app
// that then mounts shows the same conversation from what the device kept, with no spinner between.
[Collection(WebChatE2ECollections.Conversation)]
[Trait("Category", "E2E")]
public class WebChatLastVisitE2ETests(WebChatE2EFixture fixture)
{
    private static readonly Regex _runtime = new("/_framework/dotnet");

    // What was kept is painted whether or not the page was told it was being left: a reload leaves it no time
    // to write, so the screen is kept as it comes to rest too. A picture's address is a ticket that has run
    // out by the next visit: painted as it was kept, every picture on the screen was asked for again and
    // refused. The picture of the screen keeps the room each took and asks for none of them; the app draws
    // them on fresh tickets as it takes over.
    [SkippableFact]
    public async Task TheAppOpenedAgain_PaintsTheLastScreenBeforeItsRuntime_AskingForNoPictureOnItsOldTicket_AndTakesOverOnTheSameConversation()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..6];

        await StandingPage.RunAsync(fixture, async page =>
        {
            await page.Locator("input[type=file]").SetInputFilesAsync(new FilePayload
            {
                Name = "kept.png",
                MimeType = "image/png",
                Buffer = Convert.FromBase64String(
                    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==")
            });
            await Assertions.Expect(page.Locator(".composer-attachment.ready"))
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
            await QueueE2E.SendAsync(page, $"visit {tag}. Reply with one word. Do not call any tools.");
            var asked = page.Locator("#app .chat-message.user", new PageLocatorOptions { HasText = $"visit {tag}" });
            await WaitForTurnKeptAsync(page, asked);
            var picture = asked.Locator(".attachment-thumbnail img");
            Task pictureDrawnAsync(string what) => Eventually.Until(
                async () => await picture.EvaluateAsync<bool>("image => image.complete && image.naturalWidth > 0"),
                what, _budget, _poll);
            await pictureDrawnAsync("the picture to be drawn");

            // Measured on its way in, a pixel can read as 1.0000076 of one.
            await Eventually.Until(
                async () => await asked.EvaluateAsync<bool>("message => message.getAnimations().length === 0"),
                "the message to be done sliding in", _budget, _poll);
            var room = (await picture.BoundingBoxAsync())!;

            await Eventually.Until(
                async () => await page.EvaluateAsync<bool>(
                    "async shown => (await window.lastVisit.read('screen:' + (location.pathname.split('/')[1] || 'default')))?.includes(shown) === true",
                    $"visit {tag}"),
                "the screen to be kept with nobody leaving", _budget, _poll);
            await KeepTheScreenAsync(page, $"visit {tag}");
            var asks = new List<string>();
            page.Request += (_, request) =>
            {
                if (request.Url.Contains("/api/attachments/"))
                {
                    lock (asks)
                    {
                        asks.Add(request.Url);
                    }
                }
            };
            var runtime = await HoldTheRuntimeAsync(page);
            await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.Commit });

            var painted = page.Locator("#last-screen .chat-message.user", new PageLocatorOptions { HasText = $"visit {tag}" });
            await Assertions.Expect(painted).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
            (await painted.EvaluateAsync<string>("message => getComputedStyle(message).animationDuration")).ShouldBe("0s");
            await Assertions.Expect(page.Locator("#app .main-layout")).ToHaveCountAsync(0);
            var paintedPicture = painted.Locator(".attachment-thumbnail img");
            await Assertions.Expect(paintedPicture).ToBeVisibleAsync();
            var paintedRoom = (await paintedPicture.BoundingBoxAsync())!;
            (paintedRoom.Width, paintedRoom.Height).ShouldBe((room.Width, room.Height));
            await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
            await page.EvaluateAsync("() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done)))");
            lock (asks)
            {
                asks.ShouldBeEmpty();
            }

            runtime.SetResult();

            await Assertions.Expect(page.Locator("#last-screen"))
                .ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 });
            await Assertions.Expect(asked).ToBeVisibleAsync();
            await Assertions.Expect(page.Locator("#app .loading-screen")).ToHaveCountAsync(0);

            // What was already on screen does not arrive again: a message fades and slides in as it is
            // drawn, and the whole conversation doing so under the painted one as it left was a flicker.
            // Neither does it when the hub's copy takes the device's place; what is said next still does.
            await QueueE2E.DrawnFromTheHubAsync(page);
            (await EntrancesAsync(page)).ShouldAllBe(duration => duration == "0s");
            await Assertions.Expect(page.Locator("html[data-taking-over]")).ToHaveCountAsync(0);
            await pictureDrawnAsync("the app to draw the picture on a ticket of its own");
            await QueueE2E.SendAsync(page, $"after {tag}. Reply with one word. Do not call any tools.");
            var next = page.Locator("#app .chat-message.user", new PageLocatorOptions { HasText = $"after {tag}" });
            await next.WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
            (await next.EvaluateAsync<string>("message => getComputedStyle(message).animationDuration")).ShouldBe("0.3s");
        });
    }

    private static Task<string[]> EntrancesAsync(IPage page) =>
        page.Locator("#app .chat-message, #app .turn-activity")
            .EvaluateAllAsync<string[]>("drawn => drawn.map(one => getComputedStyle(one).animationDuration)");

    // The app takes over a picture of itself, and the moment it does is not to be seen: every frame
    // from the picture's last holds the conversation where the picture had it, wherever the reader had
    // scrolled to when they left, since the app opens a conversation at its end and so is it painted. A new
    // conversation is a greeting and its suggestions, which fade and slide in when they are drawn: drawn
    // under a picture of themselves, they had only begun to when the picture left.
    [SkippableFact]
    public async Task TheAppTakingOver_DrawsNothingArriving_AndHoldsTheConversationWhereThePictureHadIt()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..6];

        await StandingPage.RunAsync(fixture, async page =>
        {
            await Assertions.Expect(page.Locator("#app .suggestion-chips")).ToBeVisibleAsync();
            await Eventually.Until(
                async () => await page.EvaluateAsync<bool>(
                    """
                    async () => {
                        window.dispatchEvent(new Event('pagehide'));
                        return (await window.lastVisit.read('screen:' + (location.pathname.split('/')[1] || 'default')))?.includes('suggestion-chips') === true;
                    }
                    """),
                "the screen to be kept", _budget, _poll);
            await page.AddInitScriptAsync(FramesScript);
            await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.Commit });
            await AppOnScreenAsync(page);
            await Assertions.Expect(page.Locator("#app .suggestion-chips")).ToBeVisibleAsync();
            await Eventually.Settle();
            await ThePictureAndEveryFrameAfterAreTheSameAsync(page);

            await SelectAgentAsync(page);
            var filler = string.Join(" ", Enumerable.Repeat("A line long enough that the conversation scrolls on a phone.", 8));
            foreach (var turn in new[] { "one", "two", "three" })
            {
                await QueueE2E.SendAsync(page, $"{turn} {tag}. Reply with one word. Do not call any tools. {filler}");
                await WaitForTurnKeptAsync(page, page.Locator("#app .chat-message.user", new PageLocatorOptions { HasText = $"{turn} {tag}" }));
            }

            await page.Locator("#app .messages-area").EvaluateAsync("area => area.scrollTop = area.scrollHeight - area.clientHeight - 30");
            // Kept whole, down to the last reply, and over: the page writes while a turn runs too, and a copy that
            // ends at the question, or holds the reply as one still being written, is drawn shorter than the picture
            // until the hub's is drawn over it.
            await Eventually.Until(
                async () => await page.EvaluateAsync<bool>(
                    """
                    async () => {
                        const database = await new Promise(resolve => { const open = indexedDB.open('webchat-last-visit'); open.onsuccess = () => resolve(open.result); });
                        const kept = await new Promise(resolve => { const all = database.transaction('kept').objectStore('kept').getAll(); all.onsuccess = () => resolve(all.result); });
                        database.close();
                        const shown = [...document.querySelectorAll('#app .chat-message')].at(-1)?.innerText ?? '';
                        return kept.some(entry => {
                            if (!entry.key.startsWith('conversation:') || !entry.json.includes('three ')) {
                                return false;
                            }

                            const copy = JSON.parse(entry.json);
                            const last = copy.messages?.at(-1);
                            return !copy.running && last?.role !== 'user' && !!last?.content?.trim() && shown.includes(last.content.trim());
                        });
                    }
                    """),
                "the conversation to be kept", _budget, _poll);
            await KeepTheScreenAsync(page, $"three {tag}");
            await page.AddInitScriptAsync(ConnectedBeforeTheDeviceIsReadScript);
            await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.Commit });
            await QueueE2E.DrawnFromTheHubAsync(page);
            await Eventually.Settle();
            await ThePictureAndEveryFrameAfterAreTheSameAsync(page);

            // Reloaded with no copy of it on the device, as a moment after it was opened: it is awaited, and
            // the greeting of a new conversation is never on screen in its place.
            await page.EvaluateAsync(
                """
                async () => {
                    const database = await new Promise(resolve => { const open = indexedDB.open('webchat-last-visit'); open.onsuccess = () => resolve(open.result); });
                    await new Promise(resolve => {
                        const deleting = database.transaction('kept', 'readwrite');
                        deleting.objectStore('kept').delete(IDBKeyRange.bound('conversation:', 'conversation;'));
                        deleting.oncomplete = resolve;
                    });
                    database.close();
                }
                """);
            await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.Commit });
            await QueueE2E.DrawnFromTheHubAsync(page);
            var greeted = await page.EvaluateAsync<int>("() => window.__frames.filter(frame => frame.painted === null && frame.app && frame.app.split(' ')[1] !== '-').length");
            greeted.ShouldBe(0, "frames that greeted a new conversation");
        }, isMobile: true, spoilsIt: true);
    }

    // A good line's order of things, every time: the connection is up before the device's copy is read, and the
    // hub's first answer comes after the picture has left. A live connection taken for the hub having answered
    // left the copy undrawn, and an empty screen in between.
    private const string ConnectedBeforeTheDeviceIsReadScript =
        """
        (() => {
            const once = holds => new Promise(resolve => {
                const look = () => holds() ? resolve() : setTimeout(look, 5);
                look();
            });
            const connected = once(() => document.querySelector('#app [data-connection=connected]'));
            const pictureLeft = once(() => document.querySelector('#app .main-layout') && !document.getElementById('last-screen'));

            // The first message is the handshake's, which is what makes the connection live.
            window.WebSocket = class extends WebSocket {
                addEventListener(type, listener, options) {
                    let handshake = true;
                    super.addEventListener(type, type !== 'message' ? listener : event => {
                        if (handshake) {
                            handshake = false;
                            listener(event);
                        } else {
                            pictureLeft.then(() => listener(event));
                        }
                    }, options);
                }
            };

            let kept;
            Object.defineProperty(window, 'lastVisit', {
                get: () => kept,
                set: storage => kept = {
                    ...storage,
                    read: async key => {
                        if (key.startsWith('conversation:')) {
                            await connected;
                        }

                        return await storage.read(key);
                    }
                }
            });
        })();
        """;

    private sealed class Frame
    {
        public string? Painted { get; set; }
        public string? App { get; set; }
    }

    // Each frame as it is drawn: where the last message, the greeting and its suggestions are and how
    // opaque, in the picture while there is one and in the app. Not those with the line of a connection that takes
    // longer than it is given: that is news, and has room of its own. The picture stays until the app has drawn: the
    // twenty seconds it gives up after are less than a loaded machine takes to.
    private const string FramesScript =
        """
        (() => {
            const frames = window.__frames = [];
            const later = window.setTimeout;
            window.setTimeout = (run, ms, ...rest) => {
                if (ms !== 20_000) {
                    return later(run, ms, ...rest);
                }

                window.__staysUntilTheAppHasDrawn = true;
                return 0;
            };
            const drawn = root => {
                const of = element => {
                    const box = element.getBoundingClientRect();
                    return Math.round(box.top) + '/' + Math.round(Number(getComputedStyle(element).opacity) * 100);
                };
                const shown = [[...document.querySelectorAll(root + ' .chat-message')].at(-1),
                    document.querySelector(root + ' .empty-state'), document.querySelector(root + ' .suggestion-chips')];
                return shown.some(Boolean) ? shown.map(element => element ? of(element) : '-').join(' ') : null;
            };
            // Read once the frame is drawn: a frame's own callbacks run before what settles it (the
            // conversation following its end as a row grows), and would read what is never shown.
            const afterTheFrame = new MessageChannel();
            afterTheFrame.port1.onmessage = () => {
                if (!document.querySelector('#app .chat-container > .connection-status')) {
                    const painted = document.getElementById('last-screen') ? drawn('#last-screen') ?? '' : null;
                    frames.push({ painted, app: drawn('#app') });
                }

                requestAnimationFrame(frame);
            };
            const frame = () => afterTheFrame.port2.postMessage(null);
            requestAnimationFrame(frame);
        })();
        """;

    private static async Task ThePictureAndEveryFrameAfterAreTheSameAsync(IPage page)
    {
        (await page.EvaluateAsync<bool>("() => window.__staysUntilTheAppHasDrawn === true"))
            .ShouldBeTrue("last-visit.js no longer gives the picture up after the time held here");
        // A loaded machine has drawn none since the picture left, or none without the line of its slow connection.
        await page.WaitForFunctionAsync(
            "() => window.__frames.findLastIndex(frame => frame.painted !== null) < window.__frames.length - 1", null,
            new PageWaitForFunctionOptions { Timeout = (float)_budget.TotalMilliseconds });
        await Eventually.Settle();
        var frames = await page.EvaluateAsync<Frame[]>("() => window.__frames");
        var painted = frames.LastOrDefault(frame => frame.Painted != null)?.Painted;
        painted.ShouldNotBeNullOrEmpty("the picture was never on screen");
        var after = frames.SkipWhile(frame => frame.Painted == null).SkipWhile(frame => frame.Painted != null)
            .Select(frame => frame.App).Distinct().ToList();
        after.ShouldBe([painted]);
    }

    // The visit is written a moment after the page settles, and the screen as the page is left: the
    // page says it is being left, and the wait is for what the device then holds.
    internal static readonly TimeSpan _budget = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan _poll = TimeSpan.FromMilliseconds(200);

    internal static async Task KeepTheScreenAsync(IPage page, string shown)
    {
        const string slug = "(location.pathname.split('/')[1] || 'default')";
        await Eventually.Until(
            async () => await page.EvaluateAsync<bool>(
                $"async () => (await window.lastVisit.read('visit:' + {slug}))?.includes('\"openTopicId\":\"') === true"),
            "the visit to be kept", _budget, _poll);
        await Eventually.Until(
            async () => await page.EvaluateAsync<bool>(
                $$"""
                async shown => {
                    window.dispatchEvent(new Event('pagehide'));
                    return (await window.lastVisit.read('screen:' + {{slug}}))?.includes(shown) === true;
                }
                """,
                JsonSerializer.Serialize(shown)[1..^1]),
            "the screen to be kept", _budget, _poll);
    }

    internal static async Task<TaskCompletionSource> HoldTheRuntimeAsync(IPage page)
    {
        var release = new TaskCompletionSource();
        await page.RouteAsync(_runtime, async route =>
        {
            await release.Task;
            await route.ContinueAsync();
        });
        return release;
    }
}