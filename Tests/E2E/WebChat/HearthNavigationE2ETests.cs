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
    [SkippableFact]
    public async Task DesktopViewport_ShowsTheRail_AndKeepsTheConnectionStatusInTheHeader()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        var page = await fixture.CreateSignedInPageAsync(fixture.NextUserIndex());
        await page.SetViewportSizeAsync(1280, 900);
        await page.GotoAsync(fixture.WebChatUrl, new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });

        // Drawn once the app has booted: the minute every first wait gives it.
        await page.Locator(".hearth .agent-segmented")
            .WaitForAsync(new LocatorWaitForOptions { Timeout = 60_000, State = WaitForSelectorState.Visible });
        await Assertions.Expect(page.Locator(".header .connection-status .status-dot.connected"))
            .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
        await Assertions.Expect(page.Locator(".header .header-conversation-name")).ToBeHiddenAsync();
    }

    // One page, since each boots the whole app: what its header and drawer show before a conversation and
    // with one, the agent menu closed by a tap outside it, and last the sheet opened by its handle.
    [SkippableFact]
    public async Task MobileViewport_ShowsTitleAndStatus_ClosesTheAgentMenuOutsideIt_AndExpandsOnHandleTap()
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
        await chatInput.PressAsync("Enter");

        await Assertions.Expect(page.Locator(".header .header-conversation-name"))
            .Not.ToBeEmptyAsync(new LocatorAssertionsToBeEmptyOptions { Timeout = 30_000 });
        await Assertions.Expect(page.Locator(".header .header-conversation-time")).ToBeVisibleAsync();

        // Tapping the handle cycles to half/full and reveals the search field.
        await TapHearthHandleAsync(page);
        await TapHearthHandleAsync(page);
        await Assertions.Expect(page.Locator(".hearth-search-input")).ToBeVisibleAsync();
    }

    private static async Task AssertAsTallAsync(ILocator control, ILocator beside)
    {
        await Assertions.Expect(control).ToBeVisibleAsync();
        await Assertions.Expect(beside).ToBeVisibleAsync();
        (await control.BoundingBoxAsync()).ShouldNotBeNull().Height
            .ShouldBe((await beside.BoundingBoxAsync()).ShouldNotBeNull().Height, tolerance: 1);
    }
}