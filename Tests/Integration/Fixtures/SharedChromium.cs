using Microsoft.Playwright;

namespace Tests.Integration.Fixtures;

// One headless Chromium for the in-process tests that open a page of an app: a Playwright driver and a
// browser a case were a Node process and a browser launch apiece, some two seconds of a core. A case leases
// it and gets contexts of its own, closed when the lease is; the browser ends with the test process, through
// the shared driver (TestPlaywright).
public static class SharedChromium
{
    private static readonly Lazy<Task<IBrowser>> _browser = new(LaunchAsync);

    public static async Task<Lease> LeaseAsync() => new(await _browser.Value);

    private static async Task<IBrowser> LaunchAsync()
    {
        return await (await TestPlaywright.DriverAsync()).Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = Environment.GetEnvironmentVariable("PLAYWRIGHT_HEADLESS") != "false"
        });
    }

    public sealed class Lease(IBrowser browser) : IAsyncDisposable
    {
        private readonly List<IBrowserContext> _contexts = [];

        public async Task<IBrowserContext> NewContextAsync(BrowserNewContextOptions? options = null)
        {
            var context = await browser.NewContextAsync(options);
            lock (_contexts)
            {
                _contexts.Add(context);
            }

            return context;
        }

        // A page in a context of its own, as a browser's NewPageAsync makes one.
        public async Task<IPage> NewPageAsync(BrowserNewPageOptions? options = null) =>
            await (await NewContextAsync(new BrowserNewContextOptions { ViewportSize = options?.ViewportSize })).NewPageAsync();

        public async ValueTask DisposeAsync()
        {
            IBrowserContext[] contexts;
            lock (_contexts)
            {
                contexts = [.. _contexts];
            }

            foreach (var context in contexts)
            {
                await context.CloseAsync();
            }
        }
    }
}