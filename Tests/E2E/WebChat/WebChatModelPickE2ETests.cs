using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.WebChatTopicManagementE2ETests;

namespace Tests.E2E.WebChat;

// The model chip is the open conversation's, on the desktop top bar's line under its name: a pick made in one stays with it, through opening another
// and onto the person's other device, while a new conversation is begun on the last pick.
[Collection(WebChatE2ECollections.Topics)]
[Trait("Category", "E2E")]
public class WebChatModelPickE2ETests(WebChatE2EFixture fixture)
{
    private const string Chip = ".header .agent-config-trigger";
    private static readonly LocatorAssertionsToContainTextOptions _contains = new() { Timeout = 30_000 };
    private static readonly LocatorAssertionsToHaveCountOptions _none = new() { Timeout = 30_000 };

    [SkippableFact]
    public async Task APick_IsTheOpenConversations_AndANewOneIsBegunOnTheLast()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        var tag = Guid.NewGuid().ToString("N")[..4];
        var (_, session) = await fixture.PersonAsync($"Picker {tag}", "member");
        var page = await fixture.CreatePageSignedInAsync(session);
        await page.SetViewportSizeAsync(1280, 800);
        await WebChatE2ETests.GotoWebChatAsync(page, fixture.WebChatUrl);
        await WebChatE2ETests.SelectAgentAsync(page);

        var chip = page.Locator(Chip);
        var summary = chip.Locator(".agent-config-summary");
        await Assertions.Expect(summary).ToBeVisibleAsync(_shown);
        var agentsOwn = (await summary.TextContentAsync())!;

        var first = await StartAndSettleAsync(page, tag);
        var picked = await PickAnotherModelAsync(page);
        await Assertions.Expect(page.Locator($"{Chip}.overridden")).ToBeVisibleAsync(_shown);

        // Under the conversation's name, after who sees it, and named in full.
        var name = (await page.Locator(".header-conversation-name").BoundingBoxAsync())!;
        var share = (await page.Locator(".header-conversation-share").BoundingBoxAsync())!;
        var chipBox = (await chip.BoundingBoxAsync())!;
        chipBox.Y.ShouldBeGreaterThanOrEqualTo(name.Y + name.Height - 1, "the chip is on the line under the name");
        chipBox.X.ShouldBeGreaterThanOrEqualTo(share.X + share.Width, "the chip follows the share pill");
        (await summary.EvaluateAsync<bool>("e => e.scrollWidth > e.clientWidth"))
            .ShouldBeFalse($"the chip ellipses \"{await summary.TextContentAsync()}\"");

        // A new conversation starts on the last pick; put back on the agent's own, it alone is.
        await WebChatE2ETests.ClickThroughApprovalsAsync(page, page.Locator("button[aria-label='New chat']:visible").First);
        await Assertions.Expect(summary).ToContainTextAsync(picked, _contains);
        var chatInput = page.Locator("textarea.chat-input");
        await chatInput.FillAsync($"Second {tag} for E2E — answer in one short sentence.");
        await WebChatE2ETests.SendAsync(chatInput);
        var second = page.Locator(".topic-item", new PageLocatorOptions { HasText = $"Second {tag}" });
        await Assertions.Expect(second).ToBeVisibleAsync(_shown);
        await PickModelAsync(page, agentsOwn.Split(" · ")[0]);
        await Assertions.Expect(page.Locator($"{Chip}.overridden")).ToHaveCountAsync(0, _none);

        await WebChatE2ETests.ClickThroughApprovalsAsync(page, first);
        await Assertions.Expect(summary).ToContainTextAsync(picked, _contains);
        await WebChatE2ETests.ClickThroughApprovalsAsync(page, second);
        await Assertions.Expect(summary).ToHaveTextAsync(agentsOwn, new LocatorAssertionsToHaveTextOptions { Timeout = 30_000 });

        // Held by the conversation, not the page: a device that kept nothing of it opens it on its pick.
        var other = await fixture.CreatePageSignedInAsync(session);
        await other.SetViewportSizeAsync(1280, 800);
        await WebChatE2ETests.GotoWebChatAsync(other, fixture.WebChatUrl);
        await WebChatE2ETests.SelectAgentAsync(other);
        await QueueE2E.OpenTopicPastTheOverlayAsync(other, $"Archive {tag}");
        await Assertions.Expect(other.Locator(Chip).Locator(".agent-config-summary")).ToContainTextAsync(picked, _contains);
    }

    // Persistent reasoning is an effort of the models that take it: offered while one of them is the
    // model picked, said on the chip once picked, and gone from the list with any other model.
    [SkippableFact]
    public async Task AnEffortOfOneModelsOwn_IsOfferedWhileThatModelIsPicked()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        var tag = Guid.NewGuid().ToString("N")[..4];
        var (_, session) = await fixture.PersonAsync($"Persister {tag}", "member");
        var page = await fixture.CreatePageSignedInAsync(session);
        await page.SetViewportSizeAsync(1280, 800);
        await WebChatE2ETests.GotoWebChatAsync(page, fixture.WebChatUrl);
        await WebChatE2ETests.SelectAgentAsync(page);
        var summary = page.Locator(Chip).Locator(".agent-config-summary");
        await Assertions.Expect(summary).ToBeVisibleAsync(_shown);
        var efforts = page.Locator(".header .agent-config-select option");

        await OpenModelsAsync(page);
        await page.Locator(".header .agent-config-item-name")
            .GetByText("Gemini 3.1 Flash Lite", new LocatorGetByTextOptions { Exact = true }).First.ClickAsync();
        await Assertions.Expect(efforts.Last).ToHaveTextAsync("persistent", new LocatorAssertionsToHaveTextOptions { Timeout = 30_000 });
        await page.Locator(".header .agent-config-select").SelectOptionAsync("persistent");
        await Assertions.Expect(summary).ToHaveTextAsync("Gemini 3.1 Flash Lite · persistent", new LocatorAssertionsToHaveTextOptions { Timeout = 30_000 });

        await page.Locator(".header .agent-config-combo-trigger").ClickAsync();
        await page.Locator(".header .agent-config-item-name")
            .GetByText("DeepSeek V4 Flash", new LocatorGetByTextOptions { Exact = true }).First.ClickAsync();
        await Assertions.Expect(summary).ToContainTextAsync("DeepSeek V4 Flash", _contains);
        await Assertions.Expect(summary).Not.ToContainTextAsync("persistent", _contains);
        (await efforts.AllTextContentsAsync()).ShouldNotContain("persistent");
    }

    private static async Task<string> PickAnotherModelAsync(IPage page)
    {
        await OpenModelsAsync(page);
        var item = page.Locator(".header .agent-config-item:not(.on)").First;
        var name = (await item.Locator(".agent-config-item-name").TextContentAsync())!;
        await item.ClickAsync();
        await CloseMenuAsync(page);
        return name;
    }

    private static async Task PickModelAsync(IPage page, string name)
    {
        await OpenModelsAsync(page);
        await page.Locator(".header .agent-config-item-name")
            .GetByText(name, new LocatorGetByTextOptions { Exact = true }).First.ClickAsync();
        await CloseMenuAsync(page);
    }

    private static async Task OpenModelsAsync(IPage page)
    {
        await WebChatE2ETests.ClickThroughApprovalsAsync(page, page.Locator(Chip));
        await page.Locator(".header .agent-config-combo-trigger").ClickAsync();
    }

    // The menu stays open after a pick; its trigger closes it.
    private static async Task CloseMenuAsync(IPage page)
    {
        await page.Locator(Chip).ClickAsync();
        await Assertions.Expect(page.Locator(".header .agent-config-menu")).ToBeHiddenAsync(_gone);
    }
}