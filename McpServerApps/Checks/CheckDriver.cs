using Microsoft.Playwright;

namespace McpServerApps.Checks;

// The Playwright driver every check launches or reaches its browser through. A driver is a Node process
// of its own, half a second and more to start, so one serves every check, while each check still has a
// browser of its own (CheckBrowser), which closing is how its deadline stops everything at once.
public sealed class CheckDriver : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IPlaywright? _driver;
    private int _started;

    // How many drivers have been started.
    internal int Started => Volatile.Read(ref _started);

    public async Task<IPlaywright> GetAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_driver is null)
            {
                _driver = await Playwright.CreateAsync().WaitAsync(ct);
                Interlocked.Increment(ref _started);
            }

            return _driver;
        }
        finally
        {
            _gate.Release();
        }
    }

    // A check's browser, through the driver. One that could not be had is the driver's failing only when the
    // driver no longer answers (its process ended, its connection closed): that one is started again and asked
    // once more. A driver that still answers carries every other check's browser, so a launch or a browser
    // server that failed this check alone is this check's, and the driver is kept.
    public async Task<IBrowser> OpenAsync(Func<IPlaywright, Task<IBrowser>> open, CancellationToken ct)
    {
        var playwright = await GetAsync(ct);
        try
        {
            return await open(playwright);
        }
        catch (Exception ex) when (ex is PlaywrightException or ObjectDisposedException && !ct.IsCancellationRequested)
        {
            if (await AnswersAsync(playwright))
            {
                throw;
            }

            await LostAsync(playwright);
            return await open(await GetAsync(ct));
        }
    }

    // A round trip to the driver that starts no browser.
    private static async Task<bool> AnswersAsync(IPlaywright playwright)
    {
        try
        {
            await (await playwright.APIRequest.NewContextAsync()).DisposeAsync();
            return true;
        }
        catch (Exception ex) when (ex is PlaywrightException or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
    }

    // One already replaced is left be.
    private async Task LostAsync(IPlaywright driver)
    {
        await _gate.WaitAsync();
        try
        {
            if (ReferenceEquals(_driver, driver))
            {
                _driver = null;
                driver.Dispose();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            _driver?.Dispose();
            _driver = null;
        }
        finally
        {
            _gate.Release();
        }
    }
}