using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.QueueE2E;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// A question asked on the side: answered beside the conversation while its reply goes on, kept under it and nowhere
// else, and taken into it only by the person.
[Collection(WebChatE2ECollections.Rewrites)]
[Trait("Category", "E2E")]
public class SideChatE2ETests(WebChatE2EFixture fixture)
{
    private const string Story = "Write a very long and detailed story about a voyage. Do not call any tools.";

    [SkippableFact]
    public async Task AskedWithBtw_IsAnsweredBesideTheRunningReply_AndKeptUnderTheConversation()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];
        var question = $"Reply with only the word ASIDE{tag}. Do not call any tools.";

        await StandingPage.RunAsync(fixture, async page =>
        {
            var main = page.Locator(".chat-container");
            var side = page.Locator("[data-testid=side-chat]");
            var input = main.Locator("textarea.chat-input");
            var menu = page.Locator("[data-testid=side-chats-menu]");
            var stop = main.Locator("[data-testid=composer-cancel]");
            var toggle = page.Locator("[data-testid=side-chats]");

            await SendAsync(page, $"Voyage {tag}: {Story}");
            await Assertions.Expect(main.Locator(".turn-activity.live")).ToBeVisibleAsync(Within(60));

            await SendAsync(page, $"/btw {question}");

            await Assertions.Expect(side.Locator(".chat-message.assistant")).ToHaveTextAsync(new Regex($"ASIDE{tag}"), HasTextWithin(60));
            await Assertions.Expect(side.Locator(".chat-message.user")).ToContainTextAsync(question);
            await Assertions.Expect(stop).ToBeVisibleAsync();
            await Assertions.Expect(input).ToHaveValueAsync("");
            (await main.InnerTextAsync()).ShouldNotContain($"ASIDE{tag}");

            // Its agent's word for where these come from, unsent: the person sends them, or does not.
            await ClickThroughApprovalsAsync(page, side.Locator("[data-testid=side-chat-add]"));
            await Assertions.Expect(input).ToHaveValueAsync(new Regex($@"^From a side chat:\n\n> ASIDE{tag}"));
            await Assertions.Expect(side).ToBeVisibleAsync();
            await input.FillAsync("");

            // Closed, it is under its conversation and in no list of conversations.
            await ClickThroughApprovalsAsync(page, side.Locator("[data-testid=side-chat-close]"));
            await Assertions.Expect(side).ToHaveCountAsync(0);
            await Assertions.Expect(page.Locator(".topic-item", new PageLocatorOptions { HasText = $"ASIDE{tag}" })).ToHaveCountAsync(0);
            await Assertions.Expect(toggle).ToHaveAccessibleNameAsync("1 side chat");
            await ClickThroughApprovalsAsync(page, toggle);
            await Assertions.Expect(menu).ToBeVisibleAsync();
            await StillAsync(menu);
            await ClickThroughApprovalsAsync(page, page.Locator("[data-testid=side-chats-pick]"));
            await Assertions.Expect(side.Locator(".chat-message.assistant")).ToHaveTextAsync(new Regex($"ASIDE{tag}"));

            await ClickThroughApprovalsAsync(page, stop);
            await IdleAsync(page);

            // From what the hub kept, on a page that never held it, and gone from there with its conversation.
            var other = await StandingPage.OnTheirOtherDeviceAsync(fixture, page, $"Voyage {tag}");
            await ClickThroughApprovalsAsync(other, other.Locator("[data-testid=side-chats]"));
            await ClickThroughApprovalsAsync(other, other.Locator("[data-testid=side-chats-pick]"));
            await Assertions.Expect(other.Locator("[data-testid=side-chat] .chat-message.assistant"))
                .ToHaveTextAsync(new Regex($"ASIDE{tag}"), HasTextWithin(30));

            var row = page.Locator(".topic-item", new PageLocatorOptions { HasText = $"Voyage {tag}" });
            await ClickThroughApprovalsAsync(page, row.Locator(".topic-actions-btn"));
            await ClickThroughApprovalsAsync(page, row.Locator(".confirm-delete-btn"));
            await Assertions.Expect(side).ToHaveCountAsync(0);
            await Assertions.Expect(other.Locator("[data-testid=side-chat]")).ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });
        }, size: (1440, 900));
    }

    [SkippableFact]
    public async Task WordsSelectedInAnAnswer_WaitQuotedInASideChat_AndOneNeverUsedIsGoneOnceClosed()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];

        await StandingPage.RunAsync(fixture, async page =>
        {
            var side = page.Locator("[data-testid=side-chat]");
            var ask = page.Locator("[data-testid=selected-words]");
            var toggle = page.Locator("[data-testid=side-chats]");
            await SendAsync(page, $"Reply with only the word QUOTED{tag}. Do not call any tools.");
            var answer = page.Locator(".chat-container .chat-message.assistant .message-content");
            await Assertions.Expect(answer).ToHaveTextAsync(new Regex($"QUOTED{tag}"), HasTextWithin(60));
            await IdleAsync(page);

            await answer.Locator("p").SelectTextAsync();
            await Assertions.Expect(ask).ToHaveTextAsync(new Regex("Ask in side chat"));
            await ClickThroughApprovalsAsync(page, ask);

            var aside = side.Locator("textarea.chat-input");
            await Assertions.Expect(aside).ToHaveValueAsync($"> QUOTED{tag}\n\n", new LocatorAssertionsToHaveValueOptions { Timeout = 30_000 });
            await Assertions.Expect(aside).ToBeFocusedAsync();
            await Assertions.Expect(side.Locator(".chat-message")).ToHaveCountAsync(0);
            await Assertions.Expect(ask).ToHaveCountAsync(0);

            await ClickThroughApprovalsAsync(page, side.Locator("[data-testid=side-chat-close]"));
            await Assertions.Expect(side).ToHaveCountAsync(0);
            await Assertions.Expect(toggle).ToHaveAccessibleNameAsync("Side chat");
        }, size: (1440, 900));
    }

    // A phone has no room for two: the side chat is over the conversation, and out of its way once what was wanted of it
    // is in the conversation's box.
    [SkippableFact]
    public async Task OnAPhone_ItCoversTheConversation_UntilItsAnswerIsTakenThere()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..4];

        await StandingPage.RunAsync(fixture, async page =>
        {
            var side = page.Locator("[data-testid=side-chat]");
            await SendAsync(page, $"Reply with only the word MAIN{tag}. Do not call any tools.");
            await Assertions.Expect(page.Locator(".chat-container .chat-message.assistant")).ToHaveTextAsync(new Regex($"MAIN{tag}"), HasTextWithin(60));
            await IdleAsync(page);

            var input = page.Locator(".chat-container textarea.chat-input");
            await input.FillAsync($"/side Reply with only the word ASIDE{tag}. Do not call any tools.");
            await ClickThroughApprovalsAsync(page, page.Locator(".chat-container [data-testid=composer-send]"));
            await Assertions.Expect(side.Locator(".chat-message.assistant")).ToHaveTextAsync(new Regex($"ASIDE{tag}"), HasTextWithin(60));
            await StillAsync(side);

            var panel = (await side.BoundingBoxAsync()).ShouldNotBeNull();
            (panel.X, panel.Y, panel.Width).ShouldBe((0, 0, page.ViewportSize!.Width));
            (panel.Y + panel.Height).ShouldBe(page.ViewportSize.Height);

            await ClickThroughApprovalsAsync(page, side.Locator("[data-testid=side-chat-add]"));
            await Assertions.Expect(side).ToHaveCountAsync(0);
            await Assertions.Expect(input).ToHaveValueAsync(new Regex($"> ASIDE{tag}"));

            var menu = page.Locator("[data-testid=side-chats-menu]");
            await ClickThroughApprovalsAsync(page, page.Locator("[data-testid=side-chats]"));
            await Assertions.Expect(menu).ToBeVisibleAsync();
            await StillAsync(menu);
            var listed = (await menu.BoundingBoxAsync()).ShouldNotBeNull();
            listed.X.ShouldBeGreaterThanOrEqualTo(0);
            (listed.X + listed.Width).ShouldBeLessThanOrEqualTo(page.ViewportSize.Width);
            await input.FillAsync("");

            // The line under the name holds the time, who sees the conversation and its side chats, and ran on under
            // the buttons beside it. A phone shows it whole; the narrowest there is cuts the time, and covers nothing.
            await page.SetViewportSizeAsync(320, 700);
            (await CoveredInTheTopBarAsync(page)).ShouldBeEmpty();
            await page.SetViewportSizeAsync(390, 844);
            (await CoveredInTheTopBarAsync(page)).ShouldBeEmpty();
            (await page.Locator(".header-conversation-time").EvaluateAsync<bool>("time => time.scrollWidth <= time.clientWidth")).ShouldBeTrue();
        }, size: (390, 844), hasTouch: true);
    }

    // Which of the top bar's parts lie over one another, or past the screen's edge.
    private static Task<string[]> CoveredInTheTopBarAsync(IPage page) =>
        page.EvaluateAsync<string[]>(
            """
            () => {
                const parts = [...document.querySelectorAll('.header .header-title, .header-conversation-name, .header-conversation-meta > *, .header-conversation-meta button, .header-right *:is(button, a)')]
                    .filter(part => part.checkVisibility() && !part.querySelector('button, a'))
                    .map(part => ({ name: part.className || part.tagName, box: part.getBoundingClientRect() }));
                // The name's hover plate reaches a pixel or two into the line under it.
                const apart = (a, b) => a.right <= b.left + 0.5 || b.right <= a.left + 0.5 || a.bottom <= b.top + 3 || b.bottom <= a.top + 3;
                return [
                    ...parts.filter(({ box }) => box.left < 0 || box.right > innerWidth).map(({ name }) => `${name} leaves the screen`),
                    ...parts.flatMap((one, i) => parts.slice(i + 1).filter(other => !apart(one.box, other.box)).map(other => `${one.name} over ${other.name}`))
                ];
            }
            """);

    private static LocatorAssertionsToBeVisibleOptions Within(int seconds) => new() { Timeout = seconds * 1000 };

    private static LocatorAssertionsToHaveTextOptions HasTextWithin(int seconds) => new() { Timeout = seconds * 1000 };

    private static Task StillAsync(ILocator entering) =>
        entering.EvaluateAsync("drawn => Promise.all(drawn.getAnimations().map(entrance => entrance.finished))");
}