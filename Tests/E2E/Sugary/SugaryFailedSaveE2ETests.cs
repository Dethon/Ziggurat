using System.Globalization;
using Domain.DTOs.Channel;
using Domain.Security;
using McpServerSugary.Channel;
using Microsoft.Playwright;
using Tests.E2E.Fixtures;

namespace Tests.E2E.Sugary;

// What could not be saved is said until it can: the notice of a try that failed stayed above the one that
// went through, so the log said both. No model is asked.
[Collection(WebChatE2ECollections.Sugary)]
[Trait("Category", "E2E")]
public class SugaryFailedSaveE2ETests(WebChatE2EFixture fixture)
{
    [SkippableFact]
    public async Task ASaveThatFailed_IsNoLongerSaid_OnceItGoesThrough()
    {
        Skip.If(string.IsNullOrEmpty(fixture.SugaryUrl), "Sugary stack not available");

        await using var phone = await PhoneAsync();
        var opened = await phone.APIRequest.PostAsync($"{fixture.SugaryUrl}/api/pens", new APIRequestContextOptions
        {
            DataObject = new
            {
                kind = "rapid",
                insulin = "Test",
                days = 28,
                openedOn = DateTime.UtcNow.AddDays(-9).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            }
        });
        Assert.True(opened.Ok, await opened.TextAsync());
        var page = await phone.NewPageAsync();

        await page.GotoAsync($"{fixture.SugaryUrl}/#log");
        await FailsAndThenGoesThroughAsync(page, "**/api/exercise", () => page.Locator(".tile-exercise").First.ClickAsync(
            new LocatorClickOptions { Timeout = 60_000 }));

        await page.GotoAsync($"{fixture.SugaryUrl}/#settings");
        await page.ReloadAsync();
        await FailsAndThenGoesThroughAsync(page, "**/api/pens", async () =>
        {
            await page.Locator(".pen-row .button-small").ClickAsync(new LocatorClickOptions { Timeout = 60_000 });
            await page.Locator("dialog[open]").GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "New pen" }).ClickAsync();
        });
    }

    // Two taps on Walk before the first was answered asked for two walks, and the second was refused over the first.
    [SkippableFact]
    public async Task WalkTappedTwice_IsOneWalk_WithNothingRefused()
    {
        Skip.If(string.IsNullOrEmpty(fixture.SugaryUrl), "Sugary stack not available");

        await using var phone = await PhoneAsync();
        var page = await phone.NewPageAsync();
        var asked = 0;
        var tappedTwice = new TaskCompletionSource();
        await page.RouteAsync("**/api/exercise", async route =>
        {
            if (route.Request.Method == "POST")
            {
                Interlocked.Increment(ref asked);
                await tappedTwice.Task;
            }

            await route.ContinueAsync();
        });

        await page.GotoAsync($"{fixture.SugaryUrl}/#log");
        var walk = page.Locator(".tile-exercise").First;
        await walk.WaitForAsync(new LocatorWaitForOptions { Timeout = 60_000 });
        await walk.EvaluateAsync("tile => { tile.click(); tile.click(); }");
        tappedTwice.SetResult();

        await Assertions.Expect(page.Locator(".exercise-running"))
            .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
        await Assertions.Expect(page.Locator(".notice-error")).ToHaveCountAsync(0);
        Assert.Equal(1, asked);
    }

    private async Task<IBrowserContext> PhoneAsync()
    {
        var person = await fixture.AccountForAsync(fixture.NextUserIndex());
        var browser = (await fixture.CreatePageAsync()).Context.Browser!;
        return await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 390, Height = 844 },
            ServiceWorkers = ServiceWorkerPolicy.Block,
            ExtraHTTPHeaders = Headers(person)
        });
    }

    private static async Task FailsAndThenGoesThroughAsync(IPage page, string address, Func<Task> save)
    {
        var notice = page.Locator(".notice-error");
        await page.RouteAsync(address, route => route.Request.Method == "POST" ? route.AbortAsync() : route.ContinueAsync());
        await save();
        await Assertions.Expect(notice).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = 30_000 });

        await page.UnrouteAsync(address);
        await save();
        await Assertions.Expect(page.Locator(".toast")).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30_000 });
        await Assertions.Expect(notice).ToHaveCountAsync(0);
    }

    private static Dictionary<string, string> Headers(Account person) => new()
    {
        [ForwardedAccount.UserHeader] = person.UserId,
        [ForwardedAccount.TenantHeader] = person.TenantId,
        [ForwardedAccount.RolesHeader] = "member",
        [ForwardedAccount.AssertionHeader] = TestAssertions.Of(person, SugaryChannel.ChannelId)
    };
}