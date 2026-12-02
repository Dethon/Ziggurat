using Microsoft.Playwright;

namespace Tests.Integration.Fixtures;

// One Playwright driver for every browser a test launches or connects to itself. A driver is a Node process,
// most of a second of a core to start, and a test that made a browser made one of these with it: a hundred
// a run. It ends with the test process, whose closing its pipe ends it; a test never disposes it.
public static class TestPlaywright
{
    private static readonly Lazy<Task<IPlaywright>> _driver = new(() => Playwright.CreateAsync());

    public static Task<IPlaywright> DriverAsync() => _driver.Value;

    // For a PlaywrightWebBrowser's browserFactory: Camoufox at its endpoint, through the shared driver, tried as
    // the browser tries its own (a server just started may refuse the first).
    public static Func<Task<IBrowser>> Camoufox(string? wsEndpoint) => async () =>
    {
        var driver = await DriverAsync();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await driver.Firefox.ConnectAsync(
                    wsEndpoint ?? throw new InvalidOperationException("Camoufox has no endpoint"));
            }
            catch (PlaywrightException) when (attempt < 3)
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
        }
    };
}