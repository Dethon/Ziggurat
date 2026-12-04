using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// The connection to Camoufox: made under _initLock within a deadline, and replaced when it drops.
public partial class PlaywrightWebBrowser
{
    // A connection found dead (the WebSocket dropped between calls or mid-flight) is replaced and the operation
    // run once more, so the first call after a drop is not sacrificed.
    private async Task<T> ExecuteWithReconnectAsync<T>(Func<Task<T>> operation)
    {
        var generation = await EnsureInitializedAsync();
        try
        {
            return await operation();
        }
        catch (Exception ex) when (IsConnectionClosed(ex))
        {
            // More reliable than IBrowser.IsConnected, which can stay true when only a page or context died.
            await EnsureConnectionAsync(replaceGeneration: generation);
            return await operation();
        }
    }

    private static bool IsConnectionClosed(Exception ex) =>
        BrowserSessionManager.IsConnectionClosed(ex);

    internal Task<long> EnsureInitializedAsync() => EnsureConnectionAsync(replaceGeneration: null);

    // replaceGeneration: that connection failed mid-operation, so replace it even if it still looks healthy,
    // unless another caller already did.
    private async Task<long> EnsureConnectionAsync(long? replaceGeneration)
    {
        if (replaceGeneration is null && IsConnectionHealthy())
        {
            return Volatile.Read(ref _connectionGeneration);
        }

        await _initLock.WaitAsync();
        try
        {
            if (replaceGeneration is { } stale && _connectionGeneration != stale)
            {
                return _connectionGeneration;
            }

            if (replaceGeneration is null && IsConnectionHealthy())
            {
                return _connectionGeneration;
            }

            // A dead connection's browser, contexts and sessions go first, or every call keeps failing on them.
            if (_initialized)
            {
                await ResetStaleConnectionAsync();
            }

            _browser = await WithinConnectDeadlineAsync(ConnectBrowserAsync(), CloseAsync);

            var connected = _browser;
            _anonymous = await WithinConnectDeadlineAsync(NewContextAsync(connected), _ => Task.CompletedTask,
                () => CloseAsync(connected));

            _initialized = true;
            return ++_connectionGeneration;
        }
        finally
        {
            _initLock.Release();
        }
    }

    // Gives up on a step of connecting that does not answer in time, so the next caller starts afresh.
    // `closeLate` closes what the step makes if it answers after all; `abandon` ends what it waits on.
    private async Task<T> WithinConnectDeadlineAsync<T>(Task<T> step, Func<T, Task> closeLate, Func<Task>? abandon = null)
    {
        try
        {
            return await step.WaitAsync(_connectDeadline);
        }
        catch (TimeoutException) when (!step.IsCompleted)
        {
            _ = closeLateAsync();
            _ = abandon?.Invoke();
            throw new InvalidOperationException(
                $"Could not connect to Camoufox: no answer within {_connectDeadline.TotalSeconds:0.##} s.");
        }

        async Task closeLateAsync()
        {
            try
            {
                await closeLate(await step);
            }
            catch (Exception)
            {
                // It failed in the end, so it made nothing to close.
            }
        }
    }

    private static async Task CloseAsync(IBrowser browser)
    {
        try
        {
            await browser.CloseAsync();
        }
        catch (PlaywrightException)
        {
            // Already gone.
        }
    }

    private bool IsConnectionHealthy() => _initialized && _browser?.IsConnected == true;

    private async Task ResetStaleConnectionAsync()
    {
        _initialized = false;
        _sessions.Clear();

        try
        {
            await CloseContextsAsync();

            if (_browser is not null)
            {
                await _browser.CloseAsync();
            }
        }
        catch (PlaywrightException)
        {
            // Best-effort: the connection is already gone, closing it may throw.
        }
        finally
        {
            _anonymous = null;
            _browser = null;
        }
    }

    private async Task<IBrowser> ConnectBrowserAsync()
    {
        if (browserFactory is not null)
        {
            return await browserFactory();
        }

        if (string.IsNullOrEmpty(wsEndpoint))
        {
            throw new InvalidOperationException(
                "Camoufox WebSocket endpoint is not configured. Set the CAMOUFOX__WSENDPOINT environment variable.");
        }

        _playwright ??= await Playwright.CreateAsync();

        for (var attempt = 1; attempt <= ConnectionRetryAttempts; attempt++)
        {
            try
            {
                return await _playwright.Firefox.ConnectAsync(wsEndpoint);
            }
            catch (PlaywrightException) when (attempt < ConnectionRetryAttempts)
            {
                await Task.Delay(ConnectionRetryDelayMs);
            }
        }

        throw new InvalidOperationException(
            $"Failed to connect to Camoufox at {wsEndpoint} after {ConnectionRetryAttempts} attempts.");
    }
}