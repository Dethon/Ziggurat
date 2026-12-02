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

    // A check whose browser could not be had says which driver it asked: that one may have gone (its
    // process ended, its connection closed), so the next check starts another. One already replaced is left be.
    public async Task LostAsync(IPlaywright driver)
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