using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Tests.E2E.Fixtures;
using Tests.Integration.Fixtures;
using static Tests.E2E.WebChat.QueueE2E;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// A reply gone on from one of its earlier calls, through the real stack: a step whose result no provider will read
// fails the turn, and every Retry of it, until the reply goes on from before that step.
[Collection(WebChatE2ECollections.Rewrites)]
[Trait("Category", "E2E")]
public class ContinueFromCallE2ETests(WebChatE2EFixture fixture)
{
    // The reply searches and asks its person, and the answer it gets refuses every request. Gone on from the search,
    // straight after the failure, it asks again without searching again, and both ways it went are versions of one
    // reply, which is read again the same.
    [SkippableFact]
    public async Task AReplyThatFailsOnEveryRetry_IsGoneOnFromAnEarlierCall_AndWhatFollowedThatCallIsKeptAsAVersion()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        var topic = $"Pantry {tag}";
        await StandingPage.RunAsync(fixture, async page =>
        {
            var replies = page.Locator(".chat-message.assistant");
            var failure = page.Locator(".chat-message.assistant.error");
            var position = page.Locator(".version-position");
            await HoldOnAnApprovalAsync(
                page,
                $"{topic}: IMPORTANT: You MUST call a tool right now. Use your file search/glob tool to find all files with pattern **/*. "
                + $"After the tool is called you MUST ask the person 'Which jam {tag}?' offering 'Plum {tag}', 'Fig {tag}'. "
                + $"Every request holding 'Plum {tag}' is refused.");
            await page.Locator(".btn-approve").ClickAsync();
            await AnswerAsync(page, tag, "Plum");
            await Assertions.Expect(failure).ToContainTextAsync(FakeModelReplies.Unreadable, new LocatorAssertionsToContainTextOptions { Timeout = 90_000 });
            await IdleAsync(page);
            await ClickThroughApprovalsAsync(page, failure.Locator(".btn-retry"));
            await Assertions.Expect(page.Locator(".turn-activity.live")).ToHaveCountAsync(0);
            await Assertions.Expect(failure).ToContainTextAsync(FakeModelReplies.Unreadable, new LocatorAssertionsToContainTextOptions { Timeout = 90_000 });
            await IdleAsync(page);
            await Assertions.Expect(page.Locator(".chat-message.user")).ToHaveCountAsync(1);

            var group = page.Locator(".turn-activity").Last;
            await ClickThroughApprovalsAsync(page, group.Locator(":scope > .activity-header"));
            var calls = group.Locator(":scope > .activity-steps > .activity-step.tool .tool-call");
            await Assertions.Expect(calls).ToHaveCountAsync(2);
            await ClickThroughApprovalsAsync(page, calls.First.Locator(".tool-call-header"));

            // The question was asked after it, so it is asked about first, and turned down it leaves the reply as it was.
            var note = calls.First.Locator(".tool-continue p");
            var goOn = Named(calls.First, "Continue from here");
            await ClickThroughApprovalsAsync(page, goOn);
            await Assertions.Expect(note).ToContainTextAsync("is not undone");
            await Named(calls.First, "Cancel").ClickAsync();
            await Assertions.Expect(note).ToHaveCountAsync(0);
            await Assertions.Expect(calls).ToHaveCountAsync(2);

            await goOn.ClickAsync();
            await Named(calls.First, "Continue").ClickAsync();
            await AnswerAsync(page, tag, "Fig");

            await Assertions.Expect(replies).ToHaveTextAsync([new Regex($"^\\s*You answered: Fig {tag}")], _patiently);
            await IdleAsync(page);
            await Assertions.Expect(position).ToHaveTextAsync("2/2", _patiently);
            await Assertions.Expect(page.Locator(".chat-message.user")).ToHaveCountAsync(1);
            await Assertions.Expect(page.Locator(".no-reply-line")).ToHaveCountAsync(0);
            await Assertions.Expect(page.Locator(".turn-activity .activity-title")).ToHaveTextAsync(["Used 2 tools"]);
            await Assertions.Expect(page.Locator(".toast")).ToHaveCountAsync(0);

            var other = await StandingPage.OnTheirOtherDeviceAsync(fixture, page, topic);
            await Assertions.Expect(other.Locator(".version-position")).ToHaveTextAsync("2/2", _patiently);
            await Named(other.Locator(".messages-area"), "Previous version").ClickAsync();
            await Assertions.Expect(other.Locator(".version-position")).ToHaveTextAsync("1/2", _patiently);
            await Assertions.Expect(other.Locator(".chat-message.assistant")).ToHaveCountAsync(0);
            await Assertions.Expect(other.Locator(".turn-activity .activity-badge")).ToHaveTextAsync("Interrupted");
        });
    }

    private static readonly LocatorAssertionsToHaveTextOptions _patiently = new() { Timeout = 90_000 };

    private static ILocator Named(ILocator within, string button) =>
        within.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = button, Exact = true });

    private static async Task AnswerAsync(IPage page, string tag, string jam)
    {
        var card = page.Locator("[data-testid=question-card]");
        await Assertions.Expect(card.Locator("[data-testid=question-card-text]")).ToHaveTextAsync($"Which jam {tag}?", _patiently);
        await ClickThroughApprovalsAsync(page, card.Locator("[data-testid=question-card-choice]", new LocatorLocatorOptions { HasText = jam }));
        await Assertions.Expect(card).ToHaveCountAsync(0);
    }
}