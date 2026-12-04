using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// The shared pipeline under an already-held tab lock, and the deadline every work runs within.
public partial class BrowserSessionManager
{
    // Touch, read the URL before the work, run it, decide supersede, note where the tab landed, commit the
    // lease. A page that died along the way answers the closed wall over anything the work said.
    private async Task<TabOutcome<T>> RunOnLockedTabAsync<T>(
        BrowserSession session,
        BrowserTab tab,
        StampPolicy stamping,
        bool supersedeAlways,
        Func<TabWorkContext, Task<T>> work,
        CancellationToken ct)
    {
        var startedAt = Touch(session, tab);
        var ctx = new TabWorkContext(this, session, tab, stamping, SafeUrl(tab.Page), startedAt, ct);
        try
        {
            T result;
            try
            {
                var done = await WithinDeadlineAsync(tab, ctx, () => work(ctx), ct);
                if (!done.Finished)
                {
                    return new TabOutcome<T>.Unresponsive(tab.RequestedUrl);
                }

                result = done.Result;
            }
            catch (Exception ex) when (IsConnectionClosed(ex) && tab.Page.IsClosed)
            {
                // One tab dying throws the same text as the connection dying; the closed page tells them apart.
                return new TabOutcome<T>.Closed(tab.RequestedUrl);
            }

            if (tab.Page.IsClosed)
            {
                return new TabOutcome<T>.Closed(tab.RequestedUrl);
            }

            CommitTail(session, tab, ctx, supersedeAlways);
            return new TabOutcome<T>.Ran(result);
        }
        finally
        {
            ctx.ReleaseLease();
        }
    }

    // A hung page answers no call (web-browsing.md). A bounded read finds one itself (PageReads); past the
    // deadline, or once cancelled (a person's stop, which Playwright's reads never look at), the work is
    // abandoned: its context gives the lease back and refuses another. Either way the page is closed, which
    // ends every call pending on it, so an abandoned work unwinds alone.
    private async Task<(bool Finished, T Result)> WithinDeadlineAsync<T>(
        BrowserTab tab, TabWorkContext ctx, Func<Task<T>> run, CancellationToken ct)
    {
        using var stopClock = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var deadline = Task.Delay(_workDeadline, _timeProvider, stopClock.Token);
        var work = Started(run);
        if (await Task.WhenAny(work, deadline) == work)
        {
            await stopClock.CancelAsync();
            try
            {
                return (true, await work);
            }
            catch (PageUnresponsiveException)
            {
                await CloseUnresponsiveAsync(tab);
                return (false, default!);
            }
        }

        ctx.Abandon();
        _ = work.ContinueWith(t => _ = t.Exception,
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        await CloseUnresponsiveAsync(tab);
        ct.ThrowIfCancellationRequested();
        return (false, default!);
    }

    // A work that throws before its first await throws here, not out of the deadline's handling.
    private static Task<T> Started<T>(Func<Task<T>> run)
    {
        try
        {
            return run();
        }
        catch (Exception ex)
        {
            return Task.FromException<T>(ex);
        }
    }

    private async Task CloseUnresponsiveAsync(BrowserTab tab)
    {
        try
        {
            await CloseTabPageAsync(tab).WaitAsync(_closeGrace, _timeProvider);
        }
        catch (TimeoutException)
        {
            // The connection under it is gone; its reconnect closes every page anyway.
        }
    }

    private void CommitTail(BrowserSession session, BrowserTab tab, TabWorkContext ctx, bool supersedeAlways)
    {
        var finalUrl = SafeUrl(tab.Page);

        // Other intents supersede only if the URL moved: a same-URL re-render keeps refs (ADR-0034). Before the
        // commit registers the work's fresh range, so a restamp never kills its own numbers.
        if (supersedeAlways || finalUrl != ctx.UrlBefore)
        {
            session.SupersedeRangesOf(tab);
        }

        NoteFinalUrl(session, tab, finalUrl, ctx.StartedAt);
        ctx.CommitLease();
    }

    // A page, context or connection is unusable; which one, Page.IsClosed decides at the catch site.
    internal static bool IsConnectionClosed(Exception ex) =>
        ex is PlaywrightException &&
        (ex.Message.Contains("has been closed", StringComparison.OrdinalIgnoreCase) ||
         ex.Message.Contains("Target closed", StringComparison.OrdinalIgnoreCase) ||
         ex.Message.Contains("Connection closed", StringComparison.OrdinalIgnoreCase) ||
         ex.Message.Contains("Browser closed", StringComparison.OrdinalIgnoreCase) ||
         ex.Message.Contains("disconnected", StringComparison.OrdinalIgnoreCase) ||
         ex.Message.Contains("WebSocket", StringComparison.OrdinalIgnoreCase));
}