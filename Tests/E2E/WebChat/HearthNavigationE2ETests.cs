using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;

namespace Tests.E2E.WebChat;

// What the drawer shows and where it puts things: the rail, the peek bar, the header, and the
// taps that land on a sheet which is already still.
[Collection(WebChatE2ECollections.Hearth)]
[Trait("Category", "E2E")]
public sealed class HearthNavigationE2ETests(WebChatE2EFixture fixture) : HearthE2EBase
{
    // One page, since each boots the whole app: what its header and drawer show before a conversation and
    // with one, the agent menu closed by a tap outside it, the sheet opened by its handle, and last, the
    // window widened to a desktop's, the rail with the connection status back in the header.
    [SkippableFact]
    public async Task MobileViewport_ShowsTitleAndStatus_ClosesTheAgentMenuOutsideIt_AndExpandsOnHandleTap_AndADesktopShowsTheRail()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await page.SetViewportSizeAsync(390, 844);
        await page.GotoAsync(fixture.WebChatUrl, new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });

        // The sheet is drawn once the app has booted: the minute every first wait gives it.
        await page.Locator(".hearth-peek").WaitForAsync(new LocatorWaitForOptions { Timeout = 60_000 });

        // Nothing selected yet, so the top bar carries no conversation block at all.
        await Assertions.Expect(page.Locator(".header .header-conversation")).Not.ToBeAttachedAsync();
        await Assertions.Expect(page.Locator(".hearth-peek-current")).ToBeHiddenAsync();

        // The connection indicator is a bare dot in the drawer, between the agent and model selectors.
        await Assertions.Expect(page.Locator(".hearth-peek .status-dot")).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator(".header .connection-status")).ToBeHiddenAsync();

        await WebChatE2ETests.SelectAgentAsync(page);

        // A pending approval leaked by a sibling test can be replayed onto this fresh page at any
        // moment, and .approval-modal-overlay covers the whole viewport: a plain click then spends
        // its entire timeout being intercepted, which is how a loaded run failed here. The same
        // dismiss-and-retry guard the other suites use.
        await WebChatE2ETests.ClickThroughApprovalsAsync(page, page.Locator(".hearth-peek .agent-chip"));
        var menu = page.Locator(".hearth-peek .agent-combo-menu");
        await Assertions.Expect(menu).ToBeVisibleAsync();

        // Tap the chat area well above the sheet. The dismiss backdrop has to reach up there,
        // so click by coordinate instead of by locator — the backdrop covers what we aim at.
        // An approval overlay would cover it too, and a coordinate click has no locator to retry
        // through, so clear it first.
        await WebChatE2ETests.DismissApprovalOverlayAsync(page);
        await page.Mouse.ClickAsync(195, 300);

        await Assertions.Expect(menu).Not.ToBeVisibleAsync();

        // The attach control is a label wearing the button class, so it only looks like the rest of the
        // composer for as long as it takes the same size as them. The phone breakpoint shrinks every
        // button, and a control that opts out of that shrink stands taller than the control beside it —
        // the microphone until something is typed, and Send after.
        var chatInput = page.Locator("textarea.chat-input");
        var attach = page.Locator("label.attach-button");
        await AssertAsTallAsync(attach, page.Locator("[data-testid=dictation-mic]"));
        await chatInput.FillAsync("Header title E2E check");
        await AssertAsTallAsync(attach, page.Locator("[data-testid=composer-send]"));

        // Once a conversation exists, its name and time show in the top bar.
        await WebChatE2ETests.SendAsync(chatInput);

        await Assertions.Expect(page.Locator(".header .header-conversation-name"))
            .ToContainTextAsync("Header title E2E check", new LocatorAssertionsToContainTextOptions { Timeout = 30_000 });
        await Assertions.Expect(page.Locator(".header .header-conversation-time")).ToBeVisibleAsync();

        // Tapping the handle cycles to half/full and reveals the search field.
        await TapHearthHandleAsync(page);
        await TapHearthHandleAsync(page);
        await Assertions.Expect(page.Locator(".hearth-search-input")).ToBeVisibleAsync();

        await page.SetViewportSizeAsync(1280, 900);
        await Assertions.Expect(page.Locator(".hearth .agent-segmented")).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator(".header .connection-status .status-dot.connected"))
            .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
    }

    // "+" opens a new conversation there and then: its row in the list and its name in the top bar
    // before a word is written, and on a phone the sheet it was pressed in put away, since the
    // conversation is behind it. Nothing of it is the hub's until its first message, whose own row
    // takes its place; left for another conversation with nothing sent, nothing of it stays.
    [SkippableFact]
    public async Task MobileViewport_PlusOpensANewConversationAndPutsTheSheetAway_AndNothingOfItStaysOnceAnotherIsOpened()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await page.SetViewportSizeAsync(390, 844);
        await page.GotoAsync(fixture.WebChatUrl, new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });

        // Which presses "+".
        await WebChatE2ETests.SelectAgentAsync(page);

        var newRow = page.Locator("[data-testid=new-conversation-row]");
        var headerName = page.Locator(".header .header-conversation-name");
        await Assertions.Expect(newRow).ToHaveCountAsync(1);
        await Assertions.Expect(headerName).ToHaveTextAsync("New conversation");

        var tag = Guid.NewGuid().ToString("N")[..4];
        await CreateTopicAsync(page, $"{tag} kept conversation");
        await Assertions.Expect(newRow).ToHaveCountAsync(0);
        await Assertions.Expect(headerName).ToContainTextAsync(tag);
        await WebChatE2ETests.WaitForRowsToStopMovingAsync(page, tag);

        var sheet = page.Locator(".hearth");
        await TapHearthHandleAsync(page);
        await Assertions.Expect(sheet).ToHaveClassAsync(new Regex("detent-half"));
        await WebChatE2ETests.ClickThroughApprovalsAsync(page, page.Locator(".hearth-new:visible").First);

        await Assertions.Expect(sheet).ToHaveClassAsync(new Regex("detent-peek"));
        await Assertions.Expect(newRow).ToHaveCountAsync(1);
        await Assertions.Expect(headerName).ToHaveTextAsync("New conversation");
        await Assertions.Expect(page.Locator(".message-content")).ToHaveCountAsync(0);

        await TapHearthHandleAsync(page);
        await Assertions.Expect(sheet).ToHaveClassAsync(new Regex("detent-half"));
        await Assertions.Expect(newRow).ToBeVisibleAsync();
        await WebChatE2ETests.ClickThroughApprovalsAsync(
            page, page.Locator(".topic-item", new PageLocatorOptions { HasText = tag }));

        await Assertions.Expect(newRow).ToHaveCountAsync(0);
        await Assertions.Expect(headerName).ToContainTextAsync(tag);
    }

    private static async Task AssertAsTallAsync(ILocator control, ILocator beside)
    {
        await Assertions.Expect(control).ToBeVisibleAsync();
        await Assertions.Expect(beside).ToBeVisibleAsync();
        (await control.BoundingBoxAsync()).ShouldNotBeNull().Height
            .ShouldBe((await beside.BoundingBoxAsync()).ShouldNotBeNull().Height, tolerance: 1);
    }
}