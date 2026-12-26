using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// Waiting for one document to be there, and to stop changing.
internal static class PageSettling
{
    private static readonly TimeSpan _readyDeadline = TimeSpan.FromSeconds(10);

    // The state, not the event: Playwright can miss a DOMContentLoaded fired before it listened (a fresh
    // context's first page) and wait out its timeout on a complete document. False where it is not there in time,
    // and is read as it stands.
    public static async Task<bool> ReadyAsync(IPage page, TimeSpan? within = null)
    {
        try
        {
            await page.WaitForFunctionAsync(
                "() => document.readyState === 'interactive' || document.readyState === 'complete'",
                null,
                new() { Timeout = (float)(within ?? _readyDeadline).TotalMilliseconds });
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException
                                   || (ex is PlaywrightException && !BrowserSessionManager.IsConnectionClosed(ex)))
        {
            return false;
        }
    }

    // Ramped, so a settled page waits less. Capped at 1200 ms: a longer tail cost 2.4 s on pages that never
    // settle (ads, carousels).
    private static readonly int[] _stabilityIntervalsMs = [100, 300, 400, 400];

    // Not the serialized document: up to 2 MB a check, and a spinner's inline style would count as rendering.
    // documentElement, not body: body is null on XML and frameset documents.
    private const string DomFingerprintScript =
        """
        () => {
            const root = document.documentElement;
            if (!root) return '0:0';
            return root.getElementsByTagName('*').length + ':' + (root.textContent || '').length;
        }
        """;

    // The sleeps are the only real cost, so the baseline reading is taken at once.
    public static async Task StillAsync(
        IPage page,
        CancellationToken ct = default,
        int stableCountRequired = 2,
        IReadOnlyList<int>? intervalsMs = null)
    {
        var intervals = intervalsMs ?? _stabilityIntervalsMs;
        var previousHtml = await ReadFingerprintAsync(page);
        var stableCount = 0;

        foreach (var interval in intervals)
        {
            ct.ThrowIfCancellationRequested();

            await Task.Delay(interval, ct);
            var currentHtml = await ReadFingerprintAsync(page);

            if (currentHtml is not null && currentHtml == previousHtml)
            {
                stableCount++;
                if (stableCount >= stableCountRequired)
                {
                    return;
                }
            }
            else
            {
                stableCount = 0;
            }

            previousHtml = currentHtml;
        }
    }

    // Null when the page navigated mid-reading, a change like any other; a closed page or dead connection throws.
    private static async Task<string?> ReadFingerprintAsync(IPage page)
    {
        try
        {
            return await page.EvaluateAsync<string>(DomFingerprintScript);
        }
        catch (PlaywrightException ex) when (!BrowserSessionManager.IsConnectionClosed(ex))
        {
            return null;
        }
    }
}