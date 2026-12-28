using Microsoft.Playwright;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.QueueE2E;

namespace Tests.E2E.WebChat;

// A conversation whose approvals its person skips: the test agent's whitelist lets nothing through, so a turn
// that calls a tool and ends unanswered was let through by the switch alone.
[Collection(WebChatE2ECollections.Approvals)]
[Trait("Category", "E2E")]
public class SkipApprovalsE2ETests(WebChatE2EFixture fixture)
{
    private const string Trigger = ".header .agent-config-trigger";
    private const string Mark = ".header .agent-config-waived";
    private static readonly LocatorAssertionsToHaveCountOptions _soon = new() { Timeout = 30_000 };

    [SkippableFact]
    public async Task ATool_RunsUnasked_WhereItsPersonSkipsApprovals_UntilTheyAreAskedAgain()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];

        await StandingPage.RunAsync(fixture, async page =>
        {
            // Before the first message, so its very turn is not asked about.
            await FlipAsync(page);
            await Assertions.Expect(page.Locator(Mark)).ToHaveCountAsync(1, _soon);
            await RunsUnaskedAsync(page, $"Skipping {tag}: {ToolDemand}", turn: 1);

            // Kept by the hub for the conversation, not by the page.
            await WebChatE2ETests.ReloadWebChatAsync(page);
            await OpenTopicPastTheOverlayAsync(page, $"Skipping {tag}");
            await Assertions.Expect(page.Locator(Mark)).ToHaveCountAsync(1, _soon);

            await FlipAsync(page);
            await Assertions.Expect(page.Locator(Mark)).ToHaveCountAsync(0, _soon);
            await HoldOnAnApprovalAsync(page, $"Asked {tag}: {ToolDemand}");

            // The card's own way in: this call, and the switch with it.
            var waive = page.Locator(".btn-waive");
            await Assertions.Expect(waive).ToHaveTextAsync("Approve everything in this conversation");
            await waive.ClickAsync();
            await AnsweredAsync(page, turn: 2);
            await Assertions.Expect(page.Locator(Mark)).ToHaveCountAsync(1, _soon);
            await RunsUnaskedAsync(page, $"Again {tag}: {ToolDemand}", turn: 3);
        }, (1280, 900));
    }

    // Nobody answers a card here: one shown would hold the turn open past the wait.
    private static async Task RunsUnaskedAsync(IPage page, string demand, int turn)
    {
        await SendAsync(page, demand);
        await AnsweredAsync(page, turn);
        await Assertions.Expect(page.Locator(".approval-modal")).ToHaveCountAsync(0);
    }

    private static async Task AnsweredAsync(IPage page, int turn)
    {
        await Assertions.Expect(page.Locator("#app .chat-message.assistant .message-content", new PageLocatorOptions { HasText = "Done" }))
            .ToHaveCountAsync(turn, new LocatorAssertionsToHaveCountOptions { Timeout = 90_000 });
        await Assertions.Expect(page.Locator("#app .turn-activity")).ToHaveCountAsync(turn, _soon);
        await IdleAsync(page);
    }

    private static async Task FlipAsync(IPage page)
    {
        await WebChatE2ETests.ClickThroughApprovalsAsync(page, page.Locator(Trigger));
        await page.Locator(".header .agent-config-switch").ClickAsync();
        await page.Locator(Trigger).ClickAsync();
        await Assertions.Expect(page.Locator(".header .agent-config-menu")).ToBeHiddenAsync();
    }
}