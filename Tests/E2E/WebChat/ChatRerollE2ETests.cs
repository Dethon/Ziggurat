using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.ChatEditsE2ETests;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// A reply rolled again and a conversation forked, out of ChatEditsE2ETests: with the edits' case behind
// it the class was a chain of seventy seconds, the stack's second longest.
[Collection(WebChatE2ECollections.People)]
[Trait("Category", "E2E")]
public class ChatRerollE2ETests(WebChatE2EFixture fixture)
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

        await StandingPage.RunAsync(fixture, async page =>
        {
            await ChatEditsE2ETests.SendAsync(page, $"Fork {tag}: reply with one short sentence about the sea. Do not call any tools.");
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
        });
    }
}