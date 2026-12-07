using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// Rewriting a conversation from its page: acted on straight after a reply streamed, with no reload,
// since that is when a person reaches for it. A collection of its own: queued behind the chat's other
// turns they were the run's longest chain.
[Collection(WebChatE2ECollections.Rewrites)]
[Trait("Category", "E2E")]
public class ChatEditsE2ETests(WebChatE2EFixture fixture)
{
    // One reply, rewritten every way a reply can be: rolled again (either version is shown), then forked
    // (a new topic holding the line so far), where its menu, with no room on its left, opens inside the
    // conversation. A bubble's menu opens leftward from its button, under the bubble's end; a button with no
    // room on its left (a reply stopped before it answered keeps its actions at the column's start, under its
    // activity) opens it rightward, rather than past the edge the scroller clips.
    [SkippableFact]
    public async Task AReplyJustStreamed_IsRerolledShowingEitherVersion_ForkedHoldingTheLineSoFar_AndItsMenuOpensInsideTheConversation()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        var page = await OpenAsync();

        await SendAsync(page, $"Fork {tag}: reply with one short sentence about the sea. Do not call any tools.");
        await RepliesAsync(page, 1);

        await ChooseAsync(Replies(page).Last, "Reroll");
        await Assertions.Expect(Replies(page).Last.Locator(".version-position"))
            .ToHaveTextAsync("2/2", new LocatorAssertionsToHaveTextOptions { Timeout = 180_000 });
        await IdleAsync(page);
        await Replies(page).Last.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Previous version" }).ClickAsync();
        await Assertions.Expect(Replies(page).Last.Locator(".version-position"))
            .ToHaveTextAsync("1/2", new LocatorAssertionsToHaveTextOptions { Timeout = 30_000 });

        await ChooseAsync(Replies(page).Last, "Fork from here");
        await page.Locator(".topic-item", new PageLocatorOptions { HasText = $"Fork {tag}" })
            .Filter(new LocatorFilterOptions { HasText = "(fork)" }).First
            .WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
        await Assertions.Expect(page.Locator(".chat-message.user", new PageLocatorOptions { HasText = $"Fork {tag}" }))
            .ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
        await Assertions.Expect(Replies(page)).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });

        // The reply's bubble narrowed until its button stands at the column's start, where a stopped
        // reply's stands.
        var actions = Replies(page).Last.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Message actions" });
        await Assertions.Expect(actions).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
        await page.AddStyleTagAsync(new PageAddStyleTagOptions
        {
            Content = ".chat-message.assistant { width: 5rem !important; min-width: 0 !important; max-width: 5rem !important; overflow: visible !important; }"
        });
        await ClickThroughApprovalsAsync(page, actions);

        var menu = (await page.Locator(".message-actions-menu").BoundingBoxAsync())!;
        var area = (await page.Locator(".messages-area").BoundingBoxAsync())!;
        menu.X.ShouldBeGreaterThanOrEqualTo(area.X, "the menu runs past the conversation's left edge");
        (menu.X + menu.Width).ShouldBeLessThanOrEqualTo(area.X + area.Width, "the menu runs past the conversation's right edge");
    }

    // One conversation through edits and a stop. An edited message is run again, and what it replaced is a
    // version. A reply the person stopped is kept as far as it got, and Continue carries it on in the same
    // bubble. Stopping a reply ends its turn, so the conversation can be rewritten at once, not once the
    // turn's in-flight mark expires — and the rewrite takes what it cut off every page on the topic.
    [SkippableFact]
    public async Task AnEditedMessage_IsAVersion_AStoppedReplyIsKeptAndContinuedInItsBubble_AndAfterTheStopTheConversationIsRewrittenAtOnce_OnEveryPageOnTheTopic()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        var page = await OpenAsync();

        await SendAsync(page, $"Edit {tag}: answer only OK. Do not call any tools.");
        await RepliesAsync(page, 1);

        await ChooseAsync(page.Locator(".chat-message.user").Last, "Edit");
        await page.Locator(".message-editor-text").FillAsync($"Edited {tag}: answer only YES. Do not call any tools.");
        await page.Locator(".message-editor-button.primary").ClickAsync();
        if (await page.Locator(".message-editor-warning").IsVisibleAsync())
        {
            await page.Locator(".message-editor-button.primary").ClickAsync();
        }

        var edited = page.Locator(".chat-message.user", new PageLocatorOptions { HasText = $"Edited {tag}" });
        await Assertions.Expect(edited.Locator(".version-position"))
            .ToHaveTextAsync("2/2", new LocatorAssertionsToHaveTextOptions { Timeout = 180_000 });
        await RepliesAsync(page, 1);

        await SendAsync(page, "Write a very long and detailed story about a lighthouse keeper. Do not call any tools.");
        var stop = page.Locator("[data-testid=composer-cancel]");
        await stop.WaitForAsync(new LocatorWaitForOptions { Timeout = 60_000 });
        // Stop sits beside Send while the reply runs, and with the composer emptied by the send there
        // is nothing for Send to send.
        await Assertions.Expect(page.Locator("[data-testid=composer-send]"))
            .ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = 5_000 });
        // Stopped once the reply is under way: a turn stopped before the agent began it keeps nothing.
        // Its words are its group's while it writes them, and a bubble only once it ends with them.
        await Assertions.Expect(page.Locator(".turn-activity.live .activity-writing")).ToHaveCountAsync(1,
            new LocatorAssertionsToHaveCountOptions { Timeout = 120_000 });
        await Assertions.Expect(Replies(page)).ToHaveCountAsync(1);
        await ClickThroughApprovalsAsync(page, stop);
        await IdleAsync(page);
        // The composer is empty once the message has gone, so the control that comes back when the
        // stream ends is the microphone rather than Send: one control in that spot, always the one the
        // person is about to use.
        await Assertions.Expect(stop).ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = 10_000 });
        await Assertions.Expect(page.Locator("[data-testid=dictation-mic]"))
            .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 10_000 });

        var reply = Replies(page).Last;
        await Assertions.Expect(reply.Locator(".message-interrupted")).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
        var before = (await reply.Locator(".message-content").InnerTextAsync()).Length;

        await ChooseAsync(reply, "Continue");
        await Assertions.Expect(stop).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 60_000 });

        // Grown past what was kept is the claim; the rest of a very long story is half a minute the test
        // does not need, so the continuation is stopped once it has added to the bubble.
        await GrowsPastAsync(page.Locator(".turn-activity.live .activity-writing .message-content"), before);
        if (await stop.IsVisibleAsync())
        {
            await ClickThroughApprovalsAsync(page, stop);
        }

        await IdleAsync(page);

        await Assertions.Expect(Replies(page)).ToHaveCountAsync(2, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
        await Assertions.Expect(page.Locator(".chat-message.user")).ToHaveCountAsync(2);
        var after = (await Replies(page).Last.Locator(".message-content").InnerTextAsync()).Length;
        after.ShouldBeGreaterThan(before);

        // The agent keeps the stopped turn after the stop ended its stream; once its message is named,
        // the turn is kept and over.
        var stopped = page.Locator(".chat-message.user", new PageLocatorOptions { HasText = "lighthouse" });
        await Assertions.Expect(stopped.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Message actions" }))
            .ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });

        // The same person's other page on the topic, to be told of the delete as this one is: a second
        // page of this context, since a context of its own was a sign-in and a first boot for one glance.
        var other = await page.Context.NewPageAsync();
        await GotoWebChatAsync(other, fixture.WebChatUrl);
        await ClickThroughApprovalsAsync(other, other.Locator(".topic-item", new PageLocatorOptions { HasText = $"{tag}:" }).First);
        var stoppedElsewhere = other.Locator(".chat-message.user", new PageLocatorOptions { HasText = "lighthouse" });
        await Assertions.Expect(stoppedElsewhere).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
        await Assertions.Expect(Replies(other)).ToHaveCountAsync(2, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });

        await ChooseAsync(stopped, "Delete from here", confirm: "Delete");

        await Assertions.Expect(stopped).ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
        await Assertions.Expect(Replies(page)).ToHaveCountAsync(1);
        await Assertions.Expect(page.Locator(".toast", new PageLocatorOptions { HasText = "still being written" })).ToHaveCountAsync(0);
        await Assertions.Expect(stoppedElsewhere).ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
        await Assertions.Expect(Replies(other)).ToHaveCountAsync(1);
        await Assertions.Expect(other.Locator(".chat-message.user", new PageLocatorOptions { HasText = $"Edited {tag}" })).ToHaveCountAsync(1);
    }

    private static async Task GrowsPastAsync(ILocator content, int length)
    {
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while ((await content.InnerTextAsync()).Length <= length)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"The continued reply never grew past its {length} kept characters in 2 minutes.");
            }

            await content.Page.WaitForTimeoutAsync(250);
        }
    }

    private async Task<IPage> OpenAsync()
    {
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await GotoWebChatAsync(page, fixture.WebChatUrl);
        await SelectAgentAsync(page);
        return page;
    }

    private static ILocator Replies(IPage page) =>
        page.Locator(".chat-message.assistant:not(.error)", new PageLocatorOptions { Has = page.Locator(".message-content") });

    private static async Task SendAsync(IPage page, string words)
    {
        var input = page.Locator("textarea.chat-input");
        await input.FillAsync(words);
        await input.PressAsync("Enter");
    }

    // The bubble's actions are one tap target, then the menu's item, then — for what discards or runs
    // tools again — the menu's own confirmation.
    private static async Task ChooseAsync(ILocator bubble, string item, string? confirm = null)
    {
        var page = bubble.Page;
        await ClickThroughApprovalsAsync(page, bubble.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Message actions" }));
        await page.GetByRole(AriaRole.Menuitem, new PageGetByRoleOptions { Name = item, Exact = true }).ClickAsync();
        var confirmation = page.GetByRole(AriaRole.Menuitem, new PageGetByRoleOptions { Name = confirm ?? "Run it again", Exact = true });
        if (confirm is not null || await confirmation.IsVisibleAsync())
        {
            await confirmation.ClickAsync();
        }
    }

    // A reply, its tool approvals turned down as they come; then the composer idle again.
    private static async Task RepliesAsync(IPage page, int count)
    {
        await WebChatConversationE2ETests.WaitForAssistantTextAsync(page);
        await IdleAsync(page);
        await Assertions.Expect(Replies(page)).ToHaveCountAsync(count, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });

        // The bubbles are named once the page has read the stored turn; until then they have no actions.
        await Assertions.Expect(Replies(page).Last.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Message actions" }))
            .ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
    }

    private static Task IdleAsync(IPage page) =>
        Assertions.Expect(page.Locator("[data-testid=composer-cancel]"))
            .ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = 180_000 });
}