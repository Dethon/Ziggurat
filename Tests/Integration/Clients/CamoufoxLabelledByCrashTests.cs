using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// Camoufox's Firefox kills a page's process when two script worlds read one element's
// ariaLabelledByElements, and since 1.65 Playwright reads it to name an element. Any page that uses
// aria-labelledby then crashed under a role lookup made from a second world, or after its own script
// had read the property. DockerCompose/camoufox/patch-labelledby.js has Playwright resolve the ids
// itself, as it did until 1.64; against an image without it both tests fail with "Page crashed".
[Collection(PlaywrightCollections.IsolatedSessionsC)]
public class CamoufoxLabelledByCrashTests(IsolatedSessionBrowserFixture fixture)
{
    private const string LabelledButton =
        "<!doctype html><html><body><span id='label'>No thanks</span>" +
        "<button id='reject' aria-labelledby='label'></button></body></html>";

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task ARoleLookupFromTwoWorlds_LeavesThePageStanding()
    {
        await OnPageAsync(async page =>
        {
            await page.SetContentAsync(LabelledButton);
            var button = page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "No thanks" });

            // A count runs in Playwright's own world, an evaluate in the one our scripts run in.
            (await button.CountAsync()).ShouldBe(1);
            (await button.EvaluateAllAsync<int>("els => els.length")).ShouldBe(1);
        });
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task ARoleLookupAfterThePagesOwnScriptReadTheProperty_LeavesThePageStanding()
    {
        await OnPageAsync(async page =>
        {
            await page.SetContentAsync(LabelledButton.Replace("</body>",
                "<script>document.title = document.getElementById('reject').ariaLabelledByElements.length;</script></body>"));
            (await page.TitleAsync()).ShouldBe("1", "the page's script must have read the property");

            (await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "No thanks" }).CountAsync()).ShouldBe(1);
        });
    }

    private async Task OnPageAsync(Func<IPage, Task> act)
    {
        Skip.IfNot(fixture.IsAvailable, $"Playwright not available: {fixture.InitializationError}");
        Skip.If(string.IsNullOrEmpty(fixture.WsEndpoint), "Camoufox WebSocket endpoint unknown.");

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Firefox.ConnectAsync(fixture.WsEndpoint!);
        var context = await browser.NewContextAsync();
        await act(await context.NewPageAsync());
    }
}