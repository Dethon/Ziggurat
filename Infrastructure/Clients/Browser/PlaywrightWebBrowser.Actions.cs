using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// web_action: a gesture on the element a ref names, or back on the current tab, answered by a diff or, when
// the tab navigated or a popup opened, a fresh snapshot.
public partial class PlaywrightWebBrowser
{
    public async Task<WebActionResult> ActionAsync(WebActionRequest request, CancellationToken ct = default)
    {
        try
        {
            // Only what names no ref falls to the tab last touched: back, and a gesture on the page itself.
            var outcome = request switch
            {
                { Action: WebActionType.Back } => await _sessions.OnCurrentTabAsync(
                    request.SessionId, StampPolicy.AugmentUnlessNavigated(RefNamespace.Element),
                    ctx => BackAsync(request.SessionId, ctx, ct), ct),
                { Ref: null or "" } => await ExecutePageGestureAsync(request, ct),
                _ => await ExecuteElementActionAsync(request, ct)
            };

            return outcome switch
            {
                TabOutcome<WebActionResult>.Ran ran => ran.Result,
                TabOutcome<WebActionResult>.Superseded superseded => new WebActionResult(
                    request.SessionId, WebActionStatus.RefSuperseded,
                    superseded.CurrentUrl, false, null, null, RefUrl: superseded.Url),
                TabOutcome<WebActionResult>.Closed closed => new WebActionResult(
                    request.SessionId, WebActionStatus.RefClosed,
                    null, false, null, null, RefUrl: closed.Url),
                TabOutcome<WebActionResult>.Unresponsive hung => new WebActionResult(
                    request.SessionId, WebActionStatus.Unresponsive,
                    hung.Url, false, null, UnresponsiveMessage(hung.Url)),
                TabOutcome<WebActionResult>.WithThePerson theirs => new WebActionResult(
                    request.SessionId, WebActionStatus.WithThePerson,
                    theirs.Url, false, null, WithThePersonMessage(theirs.Url)),
                _ => new WebActionResult(request.SessionId, WebActionStatus.SessionNotFound,
                    null, false, null, "Session not found. Use web_browse first.")
            };
        }
        catch (PlaywrightException ex) when (IsConnectionClosed(ex))
        {
            _sessions.Remove(request.SessionId);
            return new WebActionResult(request.SessionId, WebActionStatus.SessionNotFound,
                null, false, null, "Session lost (browser disconnected). Call web_browse to start again.");
        }
        catch (TimeoutException)
        {
            return new WebActionResult(request.SessionId, WebActionStatus.Timeout,
                null, false, null, "Operation timed out.");
        }
        catch (PlaywrightException ex)
        {
            var status = ex.Message.Contains("not found") || ex.Message.Contains("no element")
                ? WebActionStatus.ElementNotFound
                : WebActionStatus.Error;
            return new WebActionResult(request.SessionId, status,
                null, false, null, ex.Message);
        }
        catch (Exception ex)
        {
            return new WebActionResult(request.SessionId, WebActionStatus.Error,
                null, false, null, ex.Message);
        }
    }

    private async Task<TabOutcome<WebActionResult>> ExecuteElementActionAsync(
        WebActionRequest request, CancellationToken ct)
    {
        ElementActOutcome? acted = null;
        return await _sessions.OnRefAsync(
            request.SessionId, request.Ref!,
            StampPolicy.AugmentUnlessNavigated(RefNamespace.Element),
            act: async ctx =>
            {
                acted = await ActOnElementAsync(request, ctx, ct);
                return acted.ShortCircuit is { Status: WebActionStatus.ElementNotFound } gone
                    ? await WithWhatIsNewAsync(gone, ctx)
                    : acted.ShortCircuit;
            },
            answer: ctx => AnswerFromActedTabAsync(request, ctx, acted!.Before!, acted.Landing!),
            popup: new PopupAnswer<WebActionResult>(
                StampPolicy.Restamp(RefNamespace.Element),
                ctx => AnswerFromPopupAsync(request.SessionId, ctx, ct)),
            ct);
    }

    private const int MaxNewLinesLength = 4_000;

    // A ref that names nothing any more, answered with what the page has drawn since it was last listed: the
    // thing meant is mostly there under a new number, and "call web_snapshot" was a turn spent to read it.
    private async Task<WebActionResult> WithWhatIsNewAsync(WebActionResult gone, TabWorkContext ctx)
    {
        try
        {
            var first = 0;
            var snapshot = "";
            await ctx.StampAsync(async start =>
            {
                first = start;
                var captured = await _snapshotService.CaptureAsync(
                    ctx.Page, null, gone.SessionId, startNumber: start, augmentRefs: ctx.AugmentRefs);
                snapshot = captured.Snapshot;
                return captured.Stamped;
            });

            var drawn = SnapshotFind.NumberedFrom(snapshot, first);
            if (drawn.Length == 0)
            {
                return gone with { Hint = "The page drew nothing new in its place. Call web_snapshot to see what it has now." };
            }

            var cut = drawn.Length > MaxNewLinesLength ? drawn.LastIndexOf('\n', MaxNewLinesLength) : -1;
            return gone with
            {
                Snapshot = cut > 0 ? drawn[..cut] : drawn,
                Hint = "newOnThePage is what the page has now that no listing has told you: act on the one meant by its ref there"
                       + (cut > 0 ? ", or call web_snapshot for the rest of a long list." : ".")
            };
        }
        catch (PlaywrightException ex) when (!IsConnectionClosed(ex))
        {
            // On its way somewhere else: the refusal stands on its own.
            return gone;
        }
    }

    private const string StalledNavigationNote =
        "The page this led to has not answered, so what is listed is the page as it still stands. The site may be "
        + "slow or down: do not repeat the action; browse the address again later, or use another source.";

    // What the gesture led to, or what it changed on the page it stayed on.
    private async Task<WebActionResult> AnswerFromActedTabAsync(
        WebActionRequest request, TabWorkContext ctx, PageBefore before, Landing landing)
    {
        if (landing.Navigated)
        {
            // A diff of a new page would repeat all of it as removed and added.
            return await AnswerFromLandingAsync(request.SessionId, ctx, landing);
        }

        var after = await CaptureNumberedAsync(request.SessionId, ctx, null);
        var onRef = !string.IsNullOrEmpty(request.Ref);
        var gesture = (onRef, request.Value) switch
        {
            (true, _) => $"{request.Action} on {request.Ref}",
            _ when request.Point is { } point => At(request, point),
            (false, { Length: > 0 } value) => $"{request.Action} {value} on the page",
            _ => $"{request.Action} on the page"
        };
        var changes = BuildSnapshotDiff(
            before, after, TextLines(await _snapshotService.VisibleTextAsync(ctx.Page, before.ActedIn)),
            onRef ? request.Ref : null, gesture);
        var answer = await AnswerAsync(request.SessionId, ctx, landing, changes);
        return answer with
        {
            Look = answer.Dialogs.Count == 0 && answer.Downloads.Count == 0 && !landing.Stalled
                   && ShouldHaveChanged(request.Action, changes, after)
                ? new PageLook(PageLookReason.NothingChanged)
                : null
        };
    }

    // The page an action came to stand on, told from its start: with what it says, and what stands in its place.
    private async Task<WebActionResult> AnswerFromLandingAsync(string sessionId, TabWorkContext ctx, Landing landing)
    {
        var snapshot = await CaptureNumberedAsync(sessionId, ctx, null);
        var answer = await AnswerAsync(sessionId, ctx, landing, snapshot);
        return landing.Navigated
            ? answer with
            {
                Look = landing.Wall is null ? await PageLooks.OfAsync(ctx.Page, snapshot) : null,
                PageText = await PageOpenings.OfAsync(ctx.Page),
                HttpStatus = landing.HttpStatus,
                Wall = landing.Wall
            }
            : answer;
    }

    private async Task<WebActionResult> AnswerAsync(
        string sessionId, TabWorkContext ctx, Landing landing, string snapshot) =>
        new(sessionId, WebActionStatus.Success, ctx.Page.Url, landing.Navigated, snapshot, null)
        {
            Note = landing.Stalled ? StalledNavigationNote : null,
            AsPerson = IsAPersons(ctx),
            Dialogs = ctx.TakeDialogs(),
            Downloads = await ctx.TakeDownloadsAsync()
        };

    // preserveRefs: a locator depends on the data-ref attributes a capture would clear.
    private async Task<PageBefore> PageBeforeAsync(IPage page, string sessionId, IFrame actedIn)
    {
        var captured = await _snapshotService.CaptureAsync(page, null, sessionId, preserveRefs: true);
        var lines = captured.Snapshot.Split('\n');
        return new PageBefore(
            CountLines(lines.Select(Compared)),
            CountLines(TextLines(await _snapshotService.VisibleTextAsync(page, actedIn))),
            actedIn,
            RefIn(FocusedLine(lines)),
            lines.Where(line => RefIn(line) is { } held && held != AccessibilitySnapshotService.Unnumbered)
                .ToLookup(Compared, line => RefIn(line)!));
    }

    private bool IsAPersons(TabWorkContext ctx) => !ReferenceEquals(ctx.Context, _anonymous);

    private async Task<WebActionResult> AnswerFromPopupAsync(string sessionId, TabWorkContext ctx, CancellationToken ct)
    {
        using var arrival = PageArrival.AtNewPage(ctx, _gestureNavigationDeadline);
        ctx.LeftByAction = true;
        return await AnswerFromLandingAsync(sessionId, ctx, await arrival.SettleAsync(ct));
    }

    private async Task<WebActionResult> BackAsync(string sessionId, TabWorkContext ctx, CancellationToken ct)
    {
        using var arrival = await PageArrival.FromKnownPageAsync(ctx, _gestureNavigationDeadline);
        ctx.LeftByAction = true;
        try
        {
            arrival.Response = await ctx.Page.GoBackAsync(new()
            {
                WaitUntil = WaitUntilState.Commit,
                Timeout = (float)_gestureNavigationDeadline.TotalMilliseconds
            });
        }
        catch (TimeoutException)
        {
            arrival.GiveUp();
        }

        return await AnswerFromLandingAsync(sessionId, ctx, await arrival.SettleAsync(ct));
    }
}