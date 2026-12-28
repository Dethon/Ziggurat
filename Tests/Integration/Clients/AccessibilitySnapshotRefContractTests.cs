using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// A ref is a promise: web_action resolves it with
// locator.WaitForAsync(WaitForSelectorState.Visible, Timeout = 15_000), so any ref handed to the agent for
// an element Playwright will not call visible is a guaranteed 15-second dead wait ending in
// "Operation timed out." All three web_action calls in four weeks of production failed at 15.0s.
//
// Playwright's Visible means a NON-EMPTY bounding box: width > 0 AND height > 0. The snapshot's own
// visibility test must not be looser than that, or it advertises refs that cannot be acted on.
[Collection(PlaywrightCollections.IsolatedSessionsB)]
public class AccessibilitySnapshotRefContractTests(IsolatedSessionBrowserFixture fixture) : IAsyncLifetime
{
    private IBrowser? _browser;
    private IBrowserContext? _context;

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(fixture.WsEndpoint))
        {
            return;
        }

        // Through the run's one driver (TestPlaywright): a driver a case was a Node process apiece.
        _browser = await (await TestPlaywright.DriverAsync()).Firefox.ConnectAsync(fixture.WsEndpoint!);
        _context = await _browser.NewContextAsync();
    }

    public async Task DisposeAsync()
    {
        if (_context != null)
        {
            await _context.CloseAsync();
        }

        if (_browser != null)
        {
            try
            {
                await _browser.CloseAsync();
            }
            catch (PlaywrightException)
            {
                // already gone
            }
        }

    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task CaptureAsync_ElementPlaywrightWillNotSeeAsVisible_IsNotGivenARef()
    {
        Skip.If(string.IsNullOrEmpty(fixture.WsEndpoint), "Camoufox WebSocket endpoint unknown.");
        (string Id, string Style)[] unreachable =
        [
            ("zero-height", "width:120px;height:0"), ("zero-width", "width:0;height:32px"),
            ("zero-size-fixed", "position:fixed;width:0;height:0")
        ];

        var page = await _context!.NewPageAsync();
        await page.SetContentAsync(
            "<!doctype html><html><body>" +
            string.Concat(unreachable.Select(button =>
                $"<button id='{button.Id}' style='{button.Style};overflow:hidden;padding:0;border:0'>Hidden action</button>")) +
            "<button id='real'>Real action</button>" +
            "</body></html>");

        var service = new AccessibilitySnapshotService();
        var result = await service.CaptureAsync(new(page, TimeProvider.System));

        // Whatever the snapshot advertises, Playwright must agree it is visible.
        foreach (var (id, _) in unreachable)
        {
            (await page.Locator($"#{id}").IsVisibleAsync()).ShouldBeFalse(
                $"precondition: Playwright must consider the {id} element invisible");
            (await page.Locator($"#{id}[data-ref]").CountAsync()).ShouldBe(
                0, $"a {id} element must not be advertised as an actionable ref");
        }

        (await page.Locator("#real[data-ref]").CountAsync()).ShouldBe(
            1, "a normally sized button must still get a ref");
        result.Snapshot.RefCount.ShouldBe(1);
    }
}