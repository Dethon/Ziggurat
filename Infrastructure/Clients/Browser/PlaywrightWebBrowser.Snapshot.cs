using Domain.Contracts;

namespace Infrastructure.Clients.Browser;

// web_snapshot, and the numbered capture every snapshot-answering call stamps through.
public partial class PlaywrightWebBrowser
{
    public async Task<SnapshotResult> SnapshotAsync(SnapshotRequest request, CancellationToken ct = default)
    {
        try
        {
            // Only the page-less form falls to the tab last touched, which a parallel browse may have moved.
            // A look at a page keeps the refs on it (web-browsing.md): only a new document draws all new ones.
            Task<SnapshotResult> capture(TabWorkContext ctx) => CaptureSnapshotAsync(request, ctx);
            var stamping = StampPolicy.AugmentUnlessNavigated(RefNamespace.Element);
            // A ref names its tab, as it does for an action.
            var outcome = request switch
            {
                { Near: { } near } => await _sessions.OnRefAsync(request.SessionId, near, stamping, capture, ct),
                { ForUrl: { } url } => await _sessions.OnUrlAsync(
                    request.SessionId, url, await ContextForAsync(request.Person), stamping, capture, ct),
                _ => await _sessions.OnCurrentTabAsync(request.SessionId, stamping, capture, ct)
            };

            return outcome switch
            {
                TabOutcome<SnapshotResult>.Ran ran => ran.Result,
                TabOutcome<SnapshotResult>.Superseded superseded => new SnapshotResult(
                    request.SessionId, superseded.CurrentUrl, null, 0,
                    $"Ref {request.Near} belongs to a page this tab has left.")
                {
                    Refusal = SnapshotRefusal.RefGone
                },
                TabOutcome<SnapshotResult>.Closed closed => new SnapshotResult(
                    request.SessionId, closed.Url, null, 0, "That tab has been closed.")
                {
                    Refusal = SnapshotRefusal.TabClosed
                },
                TabOutcome<SnapshotResult>.Unresponsive hung => new SnapshotResult(
                    request.SessionId, hung.Url, null, 0, UnresponsiveMessage(hung.Url))
                {
                    Refusal = SnapshotRefusal.Unresponsive
                },
                TabOutcome<SnapshotResult>.WithThePerson theirs => new SnapshotResult(
                    request.SessionId, theirs.Url, null, 0, WithThePersonMessage(theirs.Url))
                {
                    Refusal = SnapshotRefusal.WithThePerson
                },
                TabOutcome<SnapshotResult>.AddressedTabGone gone => new SnapshotResult(
                    request.SessionId, gone.Url, null, 0,
                    $"The page at {gone.Url} is no longer open in this session.")
                {
                    Refusal = SnapshotRefusal.TabClosed
                },
                _ => NoSnapshotSession(request)
            };
        }
        catch (Exception ex) when (IsConnectionClosed(ex))
        {
            // The page went with the connection, and a reconnect would only give a blank one: drop the session
            // and send the caller back to web_browse. Actions and screenshots do the same.
            _sessions.Remove(request.SessionId);
            return NoSnapshotSession(request);
        }
        catch (Exception ex)
        {
            return new SnapshotResult(request.SessionId, null, null, 0, ex.Message);
        }
    }

    private static SnapshotResult NoSnapshotSession(SnapshotRequest request) =>
        new(request.SessionId, null, null, 0, "Session not found. Use web_browse first.") { Refusal = SnapshotRefusal.NoSession };

    private async Task<SnapshotResult> CaptureSnapshotAsync(SnapshotRequest request, TabWorkContext ctx)
    {
        var (captured, _) = await CaptureNumberedAsync(ctx, request.Selector, request.Near);
        if (captured.Refusal is { } refusal)
        {
            return new SnapshotResult(request.SessionId, ctx.Page.Url, null, 0, null) { Refusal = refusal };
        }

        // A find reads and numbers the whole page: the cut is of what is told, not of what is numbered.
        var told = request.Find is { } sought ? captured.Snapshot.Saying(sought) : captured.Snapshot;
        return new SnapshotResult(request.SessionId, ctx.Page.Url, told.Text, told.RefCount, null)
        {
            SelectorMatches = captured.Matched,
            // A part of the page was asked for by somebody who knows what is in it.
            Look = request is { Selector: null, Find: null, Near: null }
                ? await PageLooks.OfAsync(ctx.Page, captured.Snapshot)
                : null
        };
    }

    // The page read, and what has no ref yet given one through the tab's lease, from First on.
    private async Task<(AccessibilitySnapshotService.SnapshotCaptureResult Captured, int First)> CaptureNumberedAsync(
        TabWorkContext ctx, string? selector = null, string? near = null)
    {
        (AccessibilitySnapshotService.SnapshotCaptureResult Captured, int First) numbered = default;
        await ctx.StampAsync(async start =>
        {
            numbered = (await _snapshotService.CaptureAsync(
                ctx.Page, selector, startNumber: start, augmentRefs: ctx.AugmentRefs, near: near), start);
            return numbered.Captured.Stamped;
        });
        return numbered;
    }
}