using Microsoft.Playwright;
using Tests.E2E.Fixtures;
using static Tests.E2E.WebChat.TurnRailE2ETests;

namespace Tests.E2E.WebChat;

// The rail under a finger, out of TurnRailE2ETests into a collection whose phone is standing already.
[Collection(WebChatE2ECollections.HearthTap)]
[Trait("Category", "E2E")]
public sealed class TurnRailOnAPhoneE2ETests(WebChatE2EFixture fixture)
{
    [SkippableFact]
    public async Task OnAPhone_TappingAStripJumpsToItsTurn()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WebChatUrl), "WebChat stack not available");

        await StandingPage.RunAsync(fixture, async page =>
        {
            var words = await ThreeTurnsAsync(page);

            var rail = (await page.Locator(".turn-rail-track").BoundingBoxAsync())!;
            await page.Touchscreen.TapAsync(rail.X + rail.Width / 2, rail.Y + 1);

            await WaitForQuestionAtTheTopAsync(page, words[0]);
            await WaitForLitAsync(page, [true, false, false]);
            await Assertions.Expect(page.Locator(".turn-rail-preview")).ToBeHiddenAsync();

            var pill = (await page.Locator(".scroll-to-end").BoundingBoxAsync())!;
            await page.Touchscreen.TapAsync(pill.X + pill.Width / 2, pill.Y + pill.Height / 2);
            await WaitForTheEndAsync(page);
        }, isMobile: true);
    }
}