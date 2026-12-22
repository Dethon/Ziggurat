using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.QueueE2E;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// A browser asking for reduced motion (Windows with its animation effects off, for one) gets no slides or
// pop-ins, but what says that something is under way keeps moving: a stopped spinner reads as a hang.
[Collection(WebChatE2ECollections.Approvals)]
[Trait("Category", "E2E")]
public class ReducedMotionE2ETests(WebChatE2EFixture fixture)
{
    [SkippableFact]
    public async Task UnderReducedMotion_ProgressKeepsMoving_AndNothingElseDoes()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];

        await StandingPage.RunAsync(fixture, async page =>
        {
            await page.EmulateMediaAsync(new PageEmulateMediaOptions { ReducedMotion = ReducedMotion.Reduce });
            await HoldOnAnApprovalAsync(page, $"Motion {tag}: {ToolDemand}");
            await page.Locator(".turn-activity.live").WaitForAsync();
            await page.Locator(".topic-streaming-indicator").First.WaitForAsync();

            // What a held reply does not show is drawn beside it, in the markup its component writes.
            await page.Locator(".chat-container").EvaluateAsync(
                """
                container => {
                    const own = container.children.length;
                    container.insertAdjacentHTML('beforeend', `
                    <div class="spinner"></div>
                    <div class="connection-status reconnecting"><svg class="status-icon"></svg></div>
                    <div class="streaming-cursor"><div class="message-content"><p>Words</p></div></div>
                    <div class="streaming-cursor"><div class="message-content"></div></div>
                    <div class="is-streaming"><span class="agent-activity-dot"></span></div>
                    <span class="dictation-pulse"></span>
                    <div class="dictation-lift"><svg class="lift-arrow"></svg></div>`);
                    window.drawnBeside = [...container.children].slice(own);
                }
                """);

            string[] progress =
            [
                ".turn-activity.live .activity-spinner",
                ".turn-activity.live .activity-title",
                ".topic-streaming-indicator span",
                ".spinner",
                ".connection-status.reconnecting .status-icon",
                ".streaming-cursor .message-content > p::after",
                ".streaming-cursor .message-content:empty::after",
                ".is-streaming .agent-activity-dot",
                ".dictation-pulse"
            ];
            string[] decoration =
            [
                ".approval-modal",
                ".chat-message",
                ".turn-activity",
                ".dictation-lift .lift-arrow"
            ];

            (await MovingAsync(page, [.. progress, .. decoration])).ShouldBe(progress);

            await page.EvaluateAsync("() => window.drawnBeside.forEach(drawn => drawn.remove())");
            await page.EmulateMediaAsync(new PageEmulateMediaOptions { ReducedMotion = ReducedMotion.Null });
        });
    }

    // Which of these are animated at a pace anybody sees, and which of those only once. One that names no animation at all throws, so a
    // renamed class cannot pass for one that was stilled.
    private static Task<string[]> MovingAsync(IPage page, string[] selectors) =>
        page.EvaluateAsync<string[]>(
            """
            selectors => selectors.flatMap(selector => {
                const [element, pseudo] = selector.split('::');
                const style = getComputedStyle(document.querySelector(element), pseudo ? '::' + pseudo : null);
                if (style.animationName === 'none') throw new Error(selector + ' has no animation');
                if (parseFloat(style.animationDuration) < 0.1) return [];
                return [style.animationIterationCount === 'infinite' ? selector : selector + ' (once)'];
            })
            """, selectors);
}