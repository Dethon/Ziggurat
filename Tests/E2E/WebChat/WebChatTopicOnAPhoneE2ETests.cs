using Microsoft.Playwright;
using Shouldly;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.WebChatTopicManagementE2ETests;

namespace Tests.E2E.WebChat;

// A conversation managed from a phone, out of WebChatTopicManagementE2ETests into a collection whose phone is
// standing already.
[Collection(WebChatE2ECollections.Flick)]
[Trait("Category", "E2E")]
public class WebChatTopicOnAPhoneE2ETests(WebChatE2EFixture fixture)
{
    // On a phone the title shows in the top bar, and that is where it is renamed: tap it, type over it,
    // press Enter; the conversation list is the proof the new name stuck. The row's actions are tapped
    // inside the sheet: neither tap opens the conversation under it, which would drop the sheet, and the
    // three buttons leave the name its room.
    [SkippableFact]
    public async Task OnAPhone_AConversationIsRenamedFromTheHeader_AndArchivedInTwoTapsInTheOpenSheet()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        var tag = Guid.NewGuid().ToString("N")[..4];

        await StandingPage.RunAsync(fixture, async page =>
        {
            var row = await StartAndSettleAsync(page, tag);

            // Renaming while the reply is still streaming races the read-marker save over the same topic key;
            // the reply is settled above.
            var renamedTo = $"Archive {tag} renamed in E2E";
            var headerName = page.Locator(".header-conversation-name");
            await Assertions.Expect(headerName).ToBeVisibleAsync(_shown);
            await WebChatE2ETests.ClickThroughApprovalsAsync(page, headerName);
            var editor = page.Locator(".header-conversation-edit");
            await Assertions.Expect(editor).ToBeFocusedAsync(new LocatorAssertionsToBeFocusedOptions { Timeout = 5_000 });
            await editor.FillAsync(renamedTo);
            await editor.PressAsync("Enter");
            await Assertions.Expect(headerName).ToHaveTextAsync(renamedTo, new LocatorAssertionsToHaveTextOptions { Timeout = 10_000 });

            await page.Locator(".hearth-handle").TapAsync();
            await page.Locator(".hearth-handle").TapAsync();
            var sheet = page.Locator(".hearth.detent-full");
            await Assertions.Expect(sheet).ToBeVisibleAsync(_shown);
            await Assertions.Expect(row).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(renamedTo), new LocatorAssertionsToHaveTextOptions { Timeout = 10_000 });

            await row.GetByLabel("Archive or delete conversation").TapAsync();
            var archive = row.GetByLabel("Archive conversation");
            await Assertions.Expect(archive).ToBeVisibleAsync(_shown);
            var name = (await row.Locator(".topic-name").BoundingBoxAsync()).ShouldNotBeNull();
            name.Width.ShouldBeGreaterThan(120);
            var cancel = (await row.GetByLabel("Cancel").BoundingBoxAsync()).ShouldNotBeNull();
            (cancel.X + cancel.Width).ShouldBeLessThanOrEqualTo(page.ViewportSize!.Width);

            await archive.TapAsync();

            await Assertions.Expect(row).ToBeHiddenAsync(_gone);
            await Assertions.Expect(sheet).ToBeVisibleAsync(_shown);
        }, isMobile: true);
    }
}