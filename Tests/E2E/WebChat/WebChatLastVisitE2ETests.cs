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
            // Kept whole, down to the last reply: the page writes while a turn runs too, and a copy that ends
            // at the question is drawn shorter than the picture until the hub's is drawn over it.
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

                            const last = JSON.parse(entry.json).messages?.at(-1);
                            return last?.role !== 'user' && !!last?.content?.trim() && shown.includes(last.content.trim());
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
    // opaque, in the picture while there is one and in the app.
    private const string FramesScript =
        """
        (() => {
            const frames = window.__frames = [];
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
                const painted = document.getElementById('last-screen') ? drawn('#last-screen') ?? '' : null;
                frames.push({ painted, app: drawn('#app') });
                requestAnimationFrame(frame);
            };
            const frame = () => afterTheFrame.port2.postMessage(null);
            requestAnimationFrame(frame);
        })();
        """;

    private static async Task ThePictureAndEveryFrameAfterAreTheSameAsync(IPage page)
    {
        var frames = await page.EvaluateAsync<Frame[]>("() => window.__frames");
        var painted = frames.LastOrDefault(frame => frame.Painted != null)?.Painted;
        painted.ShouldNotBeNullOrEmpty("the picture was never on screen");
        var after = frames.SkipWhile(frame => frame.Painted == null).SkipWhile(frame => frame.Painted != null)
            .Select(frame => frame.App).Distinct().ToList();
        after.ShouldBe([painted]);
    }

    // Opened again on a long reply that is still being written: the hub's history holds nothing of a turn
    // until it ends, and drawn by itself it took the question and the reply off the page, which came back
    // after the page had asked what was running. From the picture's last frame on, the question is there, its
    // reply is in flight and never says less than it did, through the device's copy to the hub's.
    [SkippableFact]
    public async Task TheAppOpenedAgainMidReply_NeverTakesTheRunningReplyOffTheScreen()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..6];

        await StandingPage.RunAsync(fixture, async page =>
        {
            await QueueE2E.SendAsync(page, $"before {tag}. Reply with one word. Do not call any tools.");
            await WaitForTurnKeptAsync(page, page.Locator("#app .chat-message.user", new PageLocatorOptions { HasText = $"before {tag}" }));
            await QueueE2E.SendAsync(page, $"voyage {tag}: write a very long and detailed story. Do not call any tools.");
            var writing = page.Locator("#app .turn-activity.live .activity-writing");
            await Assertions.Expect(writing).ToContainTextAsync(
                "Chapter line 20 ", new LocatorAssertionsToContainTextOptions { Timeout = 60_000 });
            await KeepTheScreenAsync(page, $"voyage {tag}");

            await page.AddInitScriptAsync(RunningReplyScript.Replace("QUESTION", $"voyage {tag}"));
            await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.Commit });
            await QueueE2E.DrawnFromTheHubAsync(page);

            // Asked of the frames, not of the page: a busy machine draws the next one long after the page changed.
            List<Moment> after = [];
            await Eventually.Until(
                async () =>
                {
                    var moments = await page.EvaluateAsync<Moment[]>("() => window.__moments");
                    after = [.. moments.SkipWhile(moment => !moment.Painted).SkipWhile(moment => moment.Painted)];
                    var fromHub = after.Where(moment => moment.From == "hub").ToList();
                    return fromHub.Count > 0 && fromHub[^1].Written > fromHub[0].Written;
                },
                "the reply to be drawn going on from the hub's copy", _budget, _poll);
            after.Select(moment => moment.From).Distinct().ShouldBe(["device", "hub"]);
            after.Where(moment => !moment.Asked || !moment.Live).Select(moment => $"{moment}").Distinct().ShouldBeEmpty();
            after.Zip(after.Skip(1)).Where(two => two.Second.Written < two.First.Written)
                .Select(two => $"{two.First} then {two.Second}").ShouldBeEmpty();
            after[0].Written.ShouldBeGreaterThan(0);

            await page.Locator("[data-testid=composer-cancel]").ClickAsync();
            await QueueE2E.IdleAsync(page);
        }, spoilsIt: true);
    }

    private sealed class Moment
    {
        public bool Painted { get; set; }
        public string? From { get; set; }
        public bool Asked { get; set; }
        public bool Live { get; set; }
        public int Written { get; set; }

        public override string ToString() => $"{From}: asked {Asked}, live {Live}, written {Written}";
    }

    // Each frame as it is drawn: whose copy the app shows, whether the question is on it, whether a reply is
    // in flight under it and how much that reply says.
    private const string RunningReplyScript =
        """
        (() => {
            const moments = window.__moments = [];
            const afterTheFrame = new MessageChannel();
            afterTheFrame.port1.onmessage = () => {
                const live = document.querySelector('#app .turn-activity.live');
                moments.push({
                    painted: !!document.getElementById('last-screen'),
                    from: document.querySelector('#app .messages-viewport')?.dataset.from ?? null,
                    asked: [...document.querySelectorAll('#app .chat-message.user')].some(one => one.innerText.includes('QUESTION')),
                    live: !!live,
                    written: live?.querySelector('.activity-writing')?.innerText.length ?? 0
                });
                requestAnimationFrame(frame);
            };
            const frame = () => afterTheFrame.port2.postMessage(null);
            requestAnimationFrame(frame);
        })();
        """;

    // What is painted is markup the page stored and parses again, which is the one way a message's
    // markup could reach the page as markup (pass 18): whatever the storage holds, nothing in it runs.
    [SkippableFact]
    public async Task APaintedScreen_RunsNothing_WhateverTheDeviceHolds()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        await StandingPage.RunAsync(fixture, async page =>
        {
            // The page keeps its own screen once at rest, over whatever is there: it is let keep one, and
            // told to keep no more, before another is put in its place.
            await Eventually.Until(
                async () => await page.EvaluateAsync<bool>(
                    "async () => (await window.lastVisit.read('screen:' + (location.pathname.split('/')[1] || 'default'))) !== null"),
                "the page to keep its screen", _budget, _poll);
            await page.EvaluateAsync(
                """
                () => window.lastVisit.keepScreenOf(null) ?? window.lastVisit.write('screen:' + (location.pathname.split('/')[1] || 'default'), JSON.stringify({
                    accent: 'red;background:url(javascript:1)',
                    html: `<div class="main-layout"><p class="painted">painted</p>
                           <img src="x" onerror="document.documentElement.dataset.xss='ran'">
                           <script>document.documentElement.dataset.xss='ran'</script>
                           <a class="link" href="javascript:document.documentElement.dataset.xss='ran'">go</a>
                           <iframe srcdoc="<script>parent.document.documentElement.dataset.xss='ran'</script>"></iframe>
                           <svg><script>document.documentElement.dataset.xss='ran'</script></svg></div>`
                }))
                """);

            var runtime = await HoldTheRuntimeAsync(page);
            await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.Commit });

            await Assertions.Expect(page.Locator("#last-screen .painted"))
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
            await Eventually.Settle();
            (await page.EvaluateAsync<string?>("() => document.documentElement.dataset.xss ?? null")).ShouldBeNull();
            (await page.Locator("#last-screen script, #last-screen iframe, #last-screen [onerror], #last-screen [href^='javascript']")
                .CountAsync()).ShouldBe(0);
            (await page.EvaluateAsync<bool>("() => document.getElementById('last-screen').inert")).ShouldBeTrue();
            runtime.SetResult();
            await Assertions.Expect(page.Locator("#last-screen"))
                .ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 });
        });
    }

    // The visit is written a moment after the page settles, and the screen as the page is left: the
    // page says it is being left, and the wait is for what the device then holds.
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _poll = TimeSpan.FromMilliseconds(200);

    private static async Task KeepTheScreenAsync(IPage page, string shown)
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

    private static async Task<TaskCompletionSource> HoldTheRuntimeAsync(IPage page)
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