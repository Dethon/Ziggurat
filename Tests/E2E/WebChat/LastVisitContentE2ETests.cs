using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.WebChatConversationE2ETests;
using static Tests.E2E.WebChat.WebChatE2ETests;
using static Tests.E2E.WebChat.WebChatLastVisitE2ETests;

namespace Tests.E2E.WebChat;

// What the app opened again shows of a reply still running, and of what the device was made to hold; the
// picture and the hand-over themselves are WebChatLastVisitE2ETests', one chain with these of eighty seconds.
[Collection(WebChatE2ECollections.Queue)]
[Trait("Category", "E2E")]
public class LastVisitContentE2ETests(WebChatE2EFixture fixture)
{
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
}