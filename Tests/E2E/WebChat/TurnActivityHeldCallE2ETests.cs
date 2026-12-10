using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.QueueE2E;
using static Tests.E2E.WebChat.TurnActivityE2ETests;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// A call held on its approval, out of TurnActivityE2ETests: three held turns in one case, half a minute
// under the full run, which made its class's chain the longest the stack had.
[Collection(WebChatE2ECollections.DictationLong)]
[Trait("Category", "E2E")]
public class TurnActivityHeldCallE2ETests(WebChatE2EFixture fixture)
{
    // Three replies held on their call, one conversation each. A page opened while the reply waits (a
    // reload, another device) draws it as it stands: one live group with the call running, drawn once,
    // which its answer then completes. A page that drew a call and left the conversation mid-turn
    // (another conversation opened, a phone backgrounded, a reconnect) picks the reply up again from its
    // stream: the answer, written while it was away, completes the call it drew rather than leaving it
    // waiting. A call the person turned down ends the reply on it: the group shows the call declined, and
    // the line said in its place follows once the turn is kept.
    [SkippableFact]
    public async Task AHeldCall_ReloadedIsDrawnOnceAndAnswered_LeftAndCameBackToIsAnsweredWhereDrawn_AndTurnedDownIsDeclinedInItsGroup()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await GotoWebChatAsync(page, fixture.WebChatUrl);
        await SelectAgentAsync(page);
        var newChat = page.Locator("button[aria-label='New chat']:visible").First;

        try
        {
            var midway = $"Midway {tag}";
            await HoldOnAnApprovalAsync(page, $"{midway}: {ToolDemand}");
            await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.NetworkIdle });
            await OpenTopicPastTheOverlayAsync(page, midway);

            // The approval's overlay covers the page, so presses are dispatched on the controls.
            var group = page.Locator(".turn-activity.live");
            await Assertions.Expect(group).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 });
            await group.Locator(".activity-header").DispatchEventAsync("click");
            await Assertions.Expect(group.Locator(".tool-call")).ToHaveCountAsync(1);
            await Assertions.Expect(group.Locator(".tool-call")).ToHaveClassAsync(new Regex(@"\brunning\b"));
            await page.Locator(".btn-approve").ClickAsync();
            await IdleAsync(page);
            await DoneAsync(page, opened: true);

            var away = $"Away {tag}";
            await ClickThroughApprovalsAsync(page, newChat);
            await HoldOnAnApprovalAsync(page, $"{away}: {ToolDemand}");
            await Assertions.Expect(page.Locator(".turn-activity.live .activity-title"))
                .ToContainTextAsync("Running", new LocatorAssertionsToContainTextOptions { Timeout = 30_000 });
            await newChat.DispatchEventAsync("click");
            await Assertions.Expect(page.Locator(".turn-activity")).ToHaveCountAsync(0);
            await page.Locator(".btn-approve").ClickAsync();
            await OpenTopicPastTheOverlayAsync(page, away);
            await IdleAsync(page);
            await DoneAsync(page, opened: false);

            await ClickThroughApprovalsAsync(page, newChat);
            await HoldOnAnApprovalAsync(page, $"Declined {tag}: {ToolDemand}");
            await page.Locator(".btn-reject").ClickAsync();
            await IdleAsync(page);
            var declined = page.Locator(".turn-activity").Last;
            await Assertions.Expect(declined.Locator(".activity-title")).ToHaveTextAsync("Used 1 tool");
            await declined.Locator(".activity-header").ClickAsync();
            await Assertions.Expect(declined.Locator(".tool-call")).ToHaveClassAsync(new Regex(@"\bdeclined\b"));
            await Assertions.Expect(page.Locator(".chat-message.assistant .message-content").Last)
                .ToContainTextAsync("was not run: it was turned down", new LocatorAssertionsToContainTextOptions { Timeout = 60_000 });
        }
        finally
        {
            await DrainPendingApprovalsAsync(page);
        }
    }
}