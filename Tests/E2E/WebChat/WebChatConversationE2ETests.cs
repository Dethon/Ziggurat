using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.WebChatE2ETests;

namespace Tests.E2E.WebChat;

// The chat's turns: a message drawn as text, a turn read back. They change
// nothing of the household, so they run beside the chat cases that read its name and agents rather
// than behind them.
[Collection(WebChatE2ECollections.Conversation)]
[Trait("Category", "E2E")]
public class WebChatConversationE2ETests(WebChatE2EFixture fixture)
{
    // A message is drawn as Markdown, never as markup: whoever wrote it — another member of a shared
    // topic, or a model talked into echoing a page — would otherwise run a script as the reader, on the
    // origin the admin API shares (pass 18: Óscar's `<img onerror>` ran in Nuria's page). Live, and
    // again from the history after a reload. (A streaming reply stopped is ChatEditsE2ETests'.)
    [SkippableFact]
    public async Task AMessageCarryingMarkup_IsShownAsText_AndRunsNothing()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");
        var tag = Guid.NewGuid().ToString("N")[..6];
        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await GotoWebChatAsync(page, fixture.WebChatUrl);
        await SelectAgentAsync(page);

        var chatInput = page.Locator("textarea.chat-input");
        await chatInput.FillAsync(
            $"markup {tag} <img src=\"x\" onerror=\"document.body.dataset.xss='ran'\"> [pulsa](javascript:document.body.dataset.xss='ran') "
            + "Reply with one word. Do not call any tools.");
        await chatInput.PressAsync("Enter");

        var bubble = page.Locator(".message-content", new PageLocatorOptions { HasText = $"markup {tag} <img" }).First;
        await bubble.WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });
        (await bubble.Locator("a").CountAsync()).ShouldBe(0);
        (await page.EvaluateAsync<string?>("() => document.body.dataset.xss ?? null")).ShouldBeNull();
        (await bubble.Locator("img").CountAsync()).ShouldBe(0);

        // The turn's end is the proof its record was written; reloading before it races the history
        // read against the agent's own persistence. Its end, not its text: a message this odd is
        // sometimes answered with a tool call, and turning that down ends the turn with no text at
        // all, which a wait for text sat out for three minutes.
        await WaitForTurnKeptAsync(page, page.Locator(".chat-message.user", new PageLocatorOptions { HasText = $"markup {tag}" }));
        await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.NetworkIdle });
        var row = page.Locator(".topic-item", new PageLocatorOptions { HasText = $"markup {tag}" }).First;
        await row.WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
        await ClickThroughApprovalsAsync(page, row);
        await QueueE2E.DrawnFromTheHubAsync(page);
        var kept = page.Locator(".message-content", new PageLocatorOptions { HasText = $"markup {tag} <img" }).First;
        await kept.WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
        (await page.EvaluateAsync<string?>("() => document.body.dataset.xss ?? null")).ShouldBeNull();
        (await kept.Locator("img").CountAsync()).ShouldBe(0);
    }

    // Returns the moment text appears. An approval holds the turn until it is answered, so one is
    // turned down as it comes; but that ends the turn with no text, so a turn that ended empty fails at
    // once. The cap is generous because a loaded machine is slow, not because the model is.
    internal static async Task WaitForAssistantTextAsync(IPage page)
    {
        var assistantMessage = page.Locator(".chat-message.assistant .message-content");
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (true)
        {
            await DismissApprovalOverlayAsync(page);
            try
            {
                await Assertions.Expect(assistantMessage.First)
                    .Not.ToBeEmptyAsync(new LocatorAssertionsToBeEmptyOptions { Timeout = 10_000 });
                break;
            }
            catch (PlaywrightException ex) when (DateTime.UtcNow < deadline)
            {
                // An approval may have arrived mid-wait; loop to reject it and keep waiting — unless
                // the turn is already over. A turned-down call ends the turn with no text
                // (ApprovalRejection), so no amount of waiting produces any: say so now.
                if (await TurnEndedWithoutTextAsync(page, assistantMessage))
                {
                    throw new InvalidOperationException(
                        "The turn ended with no assistant text: the model called a tool and its approval "
                        + "was turned down, which ends the turn. Ask the model not to call tools.", ex);
                }
            }
            catch (PlaywrightException ex)
            {
                // Past the cap. Say which wait ran out, because "expected not to be empty" on its
                // own has been read as the client failing to render a reply it did receive.
                throw new TimeoutException(
                    "No assistant text after 3 minutes. The stack's model is the fake, which answers at once, "
                    + "so the turn never reached it or its reply never reached the page.", ex);
            }
        }
    }

    // Ended, read from what says so rather than from a quiet moment: the page has named the asking
    // message from the stored turn (its actions appear only then, and never while a reply streams),
    // and the reply under it has no text.
    private static async Task<bool> TurnEndedWithoutTextAsync(IPage page, ILocator assistantMessage) =>
        await page.Locator(".chat-message.user").Last
            .GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Message actions" }).CountAsync() == 1
        && !await page.Locator("[data-testid=composer-cancel]").IsVisibleAsync()
        && await assistantMessage.CountAsync() > 0
        && string.IsNullOrWhiteSpace(await assistantMessage.Last.InnerTextAsync());

    // A turn is kept once the page has named its message from the stored turn, which it does when the
    // reply ends: the message's actions appear then and not before. Approvals are turned down as they
    // come, since one holds the turn open until it is answered.
    internal static async Task WaitForTurnKeptAsync(IPage page, ILocator asked)
    {
        var actions = asked.Last.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Message actions" });
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (true)
        {
            await DismissApprovalOverlayAsync(page);
            try
            {
                await Assertions.Expect(actions).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 10_000 });
                await Assertions.Expect(page.Locator("[data-testid=composer-cancel]"))
                    .ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = 10_000 });
                return;
            }
            catch (PlaywrightException ex) when (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("The turn was not kept after 3 minutes: its message never got its actions.", ex);
            }
            catch (PlaywrightException)
            {
                // An approval may be holding the turn; loop to turn it down and keep waiting.
            }
        }
    }
}