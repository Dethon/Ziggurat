using Microsoft.Playwright;
using Tests.E2E.Fixtures;

namespace Tests.E2E.WebChat;

// The admin area as an owner sees it, handed on by a collection's tests while they pass, as the chat's pages are
// (StandingPage): the app is started once, and each test opens the area it is about by the area's own menu. It is an
// owner of the home, whose turns every collection runs, or of the stack's second household, for a test that changes
// who the household's people are or what its agents are.
//
// An area opened shows nothing before its API has answered this opening (OpenedAgainTests), so what is read off one
// opened again is what was saved, and a test may answer for the API (RouteAsync) as long as it does before it opens
// the area.
internal static class OwnersPage
{
    // The test is told whose page it is, by the name the household knows them under.
    internal static async Task RunAsync(WebChatE2EFixture fixture, Func<IPage, string, Task> test, bool elsewhere = false)
    {
        var kind = elsewhere ? WebChatE2EFixture.PageKind.OwnerElsewhere : WebChatE2EFixture.PageKind.Owner;
        var standing = fixture.TakeStandingPage(kind) ?? await fixture.CreateStandingPageAsync(kind);
        var page = standing.Page;
        var handedOn = false;
        try
        {
            await page.UnrouteAllAsync();
            await test(page, standing.Person);
            foreach (var beside in page.Context.Pages.Where(other => other != page))
            {
                await beside.CloseAsync();
            }

            handedOn = !page.IsClosed;
        }
        finally
        {
            if (handedOn)
            {
                fixture.KeepStandingPage(standing);
            }
            else
            {
                await fixture.CloseStandingPageAsync(standing);
            }
        }
    }

    internal static Task RunAsync(WebChatE2EFixture fixture, Func<IPage, Task> test, bool elsewhere = false) =>
        RunAsync(fixture, (page, _) => test(page), elsewhere);

    // An area by its menu's name for it, opened anew where it is the one on screen.
    internal static async Task OpenAsync(WebChatE2EFixture fixture, IPage page, string area)
    {
        if (page.Url == "about:blank")
        {
            await page.GotoAsync($"{fixture.DefaultSpaceUrl}admin/{area.ToLowerInvariant()}");
            // The app's boot first, given what every page's first boot is given: beside a second suite it alone
            // outlasted the minute meant for the boot and the answer together.
            await Assertions.Expect(page.Locator("#app .loading-screen"))
                .ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 60_000 });
        }
        else
        {
            await FollowAsync(page, area == "Settings" ? "Features" : "Settings");
            await FollowAsync(page, area);
        }

        await Assertions.Expect(page.Locator(".admin-nav a.active"))
            .ToHaveTextAsync(area, new LocatorAssertionsToHaveTextOptions { Timeout = 60_000 });
    }

    private static async Task FollowAsync(IPage page, string area)
    {
        await page.Locator(".admin-nav").GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = area, Exact = true }).ClickAsync();
        await Assertions.Expect(page.Locator(".admin-nav a.active")).ToHaveTextAsync(area);
    }
}