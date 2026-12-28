using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// Camoufox's Firefox kills a page's process when two script worlds read one element's
// ariaLabelledByElements, and since 1.65 Playwright reads it to name an element. Any page that uses
// aria-labelledby then crashed under a role lookup made from a second world, or after its own script
// had read the property. DockerCompose/camoufox/patch-labelledby.js has Playwright resolve the ids
// itself, as it did until 1.64; against an image without it this fails with "Page crashed".
[Collection(PlaywrightCollections.IsolatedSessionsE)]
public class CamoufoxLabelledByCrashTests(IsolatedSessionBrowserFixture fixture)
{
    private const string LabelledButton =
        "<!doctype html><html><body><span id='label'>No thanks</span>" +
        "<button id='reject' aria-labelledby='label'></button></body></html>";

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task ARoleLookup_FromTwoWorlds_AndAfterThePagesOwnScriptReadTheProperty_LeavesThePageStanding()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WsEndpoint), "Camoufox WebSocket endpoint unknown.");
        await using var browser = await (await TestPlaywright.DriverAsync()).Firefox.ConnectAsync(fixture.WsEndpoint!);
        var page = await (await browser.NewContextAsync()).NewPageAsync();
        var button = page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "No thanks" });

        // A count runs in Playwright's own world, an evaluate in the one our scripts run in.
        await page.SetContentAsync(LabelledButton);
        (await button.CountAsync()).ShouldBe(1);
        (await button.EvaluateAllAsync<int>("els => els.length")).ShouldBe(1);

        await page.SetContentAsync(LabelledButton.Replace("</body>",
            "<script>document.title = document.getElementById('reject').ariaLabelledByElements.length;</script></body>"));
        (await page.TitleAsync()).ShouldBe("1", "the page's script must have read the property");
        (await button.CountAsync()).ShouldBe(1);
    }
}