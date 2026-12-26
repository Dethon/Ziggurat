using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// The shared pipeline under an already-held tab lock, and the deadline every work runs within.
public partial class BrowserSessionManager
{
    private Task<TabOutcome<T>> RunOnLockedTabAsync<T>(
        BrowserSession session,
        BrowserTab tab,
        StampPolicy stamping,
        bool? replaced,
        Func<TabWorkContext, Task<T>> work,
        CancellationToken ct) =>
        OnTouchedTabAsync(
            session, tab, stamping, replaced, ctx => RunPhaseAsync(tab, ctx, () => work(ctx), ct), ct);

    private async Task<TabOutcome<T>> OnTouchedTabAsync<T>(
        BrowserSession session,
        BrowserTab tab,
        StampPolicy stamping,
        bool? replaced,
        Func<TabWorkContext, Task<TabOutcome<T>>> run,
        CancellationToken ct)
    {
        if (tab.Lending is not null)
        {
            return new TabOutcome<T>.WithThePerson(SafeUrl(tab.Page));
        }

        return await CommittedAsync(
            session, tab,
            new TabWorkContext(this, session, tab, stamping, SafeUrl(tab.Page), Touch(session, tab), replaced, ct), run);
    }

    // What the work did to the tab is written down where it finished on it. A page that died along the way answers
    // the closed wall over anything the work said; an answer from a popup is not this tab's.
    private async Task<TabOutcome<T>> CommittedAsync<T>(
        BrowserSession session, BrowserTab tab, TabWorkContext ctx, Func<TabWorkContext, Task<TabOutcome<T>>> run)
    {
        try
        {
            var outcome = await run(ctx);
            if (outcome is not TabOutcome<T>.Ran { PopupAnswered: false })
            {
                return outcome;
            }

            if (tab.Page.IsClosed)
            {
                return new TabOutcome<T>.Closed(tab.RequestedUrl);
            }

            CommitTail(session, tab, ctx);
            return outcome;
        }
        finally
        {
            ctx.End();
        }
    }

    // One phase of a work, bounded on its own, so a wedge closes the page that wedged.
    private async Task<TabOutcome<T>> RunPhaseAsync<T>(
        BrowserTab tab, TabWorkContext ctx, Func<Task<T>> run, CancellationToken ct)
    {
        try
        {
            var (finished, result) = await WithinDeadlineAsync(tab, ctx, run, ct);
            return finished ? new TabOutcome<T>.Ran(result) : new TabOutcome<T>.Unresponsive(tab.RequestedUrl);
        }
        catch (Exception ex) when (IsConnectionClosed(ex) && tab.Page.IsClosed)
        {
            return new TabOutcome<T>.Closed(tab.RequestedUrl);
        }
    }

    // Past the deadline, or once cancelled (a person's stop, which Playwright's reads never look at), the work
    // is abandoned. Either way the page is closed, which ends every call pending on it, so the work unwinds alone.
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
                tab.Hung = true;
                await CloseUnresponsiveAsync(tab);
                return (false, default!);
            }
        }

        ctx.Abandon();
        tab.Hung = !ct.IsCancellationRequested;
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

    private void CommitTail(BrowserSession session, BrowserTab tab, TabWorkContext ctx)
    {
        var landing = ctx.Landing;

        // Before the commit registers the work's fresh range, so a restamp never kills its own numbers.
        if (landing.RefsDied)
        {
            session.SupersedeRangesOf(tab);
        }

        NoteFinalUrl(session, tab, landing.At, ctx.StartedAt);
        ctx.CommitLease();
    }

    // A page, context or connection is unusable: the same text for each, so Page.IsClosed decides at the catch site.
    internal static bool IsConnectionClosed(Exception ex) =>
        ex is PlaywrightException &&
        (ex.Message.Contains("has been closed", StringComparison.OrdinalIgnoreCase) ||
         ex.Message.Contains("Target closed", StringComparison.OrdinalIgnoreCase) ||
         ex.Message.Contains("Connection closed", StringComparison.OrdinalIgnoreCase) ||
         ex.Message.Contains("Browser closed", StringComparison.OrdinalIgnoreCase) ||
         ex.Message.Contains("disconnected", StringComparison.OrdinalIgnoreCase) ||
         ex.Message.Contains("WebSocket", StringComparison.OrdinalIgnoreCase));
}