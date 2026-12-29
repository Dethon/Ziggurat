using Domain.Contracts;
using Infrastructure.HtmlProcessing;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// web_action's entry, and what it answers: a diff, or a fresh snapshot where the tab navigated, went back or opened
// a window.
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
                _ => await ExecuteGestureAsync(request, ct)
            };

            return outcome switch
            {
                TabOutcome<WebActionResult>.Ran ran => ran.Result,
                TabOutcome<WebActionResult>.Superseded superseded => new WebActionResult(
                    request.SessionId, WebActionStatus.RefSuperseded,
                    superseded.CurrentUrl, false, null, null, RefUrl: superseded.Url),
                TabOutcome<WebActionResult>.Closed closed when request.Ref is null => new WebActionResult(
                    request.SessionId, WebActionStatus.TabClosed, closed.Url, false, null, null),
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
            return Failed(request, null, ex);
        }
        catch (Exception ex)
        {
            return new WebActionResult(request.SessionId, WebActionStatus.Error,
                null, false, null, ex.Message);
        }
    }

    private static WebActionResult Failed(WebActionRequest request, string? url, PlaywrightException ex) => new(
        request.SessionId,
        ex.Message.Contains("not found") || ex.Message.Contains("no element")
            ? WebActionStatus.ElementNotFound
            : WebActionStatus.Error,
        url, false, null, ex.Message);

    private const int MaxNewLinesLength = 4_000;

    // A ref that names nothing any more, answered with what the page has drawn since it was last listed: the
    // thing meant is mostly there under a new number, and "call web_snapshot" was a turn spent to read it.
    private async Task<WebActionResult> WithWhatIsNewAsync(WebActionResult gone, TabWorkContext ctx)
    {
        var (captured, first) = await CaptureNumberedAsync(ctx);
        var drawn = captured.Snapshot.NumberedFrom(first).Text;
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

    private const string StalledNavigationNote =
        "The page this led to has not answered, so what is listed is the page as it still stands. The site may be "
        + "slow or down: do not repeat the action; browse the address again later, or use another source.";

    // What the gesture led to, or what it changed on the page it stayed on.
    private async Task<WebActionResult> AnswerFromActedTabAsync(
        WebActionRequest request, TabWorkContext ctx, Gestured done)
    {
        var landing = done.Landing;
        if (landing.Navigated)
        {
            // A diff of a new page would repeat all of it as removed and added.
            return await AnswerFromLandingAsync(request.SessionId, ctx, landing);
        }

        var (captured, _) = await CaptureNumberedAsync(ctx);
        var onRef = IsOnRef(request);
        var gesture = (onRef, request.Value) switch
        {
            (true, _) => $"{request.Action} on {request.Ref}",
            _ when request.Point is { } point => At(request, point),
            (false, { Length: > 0 } value) => $"{request.Action} {value} on the page",
            _ => $"{request.Action} on the page"
        };
        var changes = new PageChanges(done.Before, await ReadingAsync(ctx.Page, captured.Snapshot, done.Aim.Frame));
        var answer = await AnswerAsync(
            request.SessionId, ctx, landing, changes.Told(gesture, onRef ? request.Ref : null));
        return answer with
        {
            Look = answer.Dialogs.Count == 0 && answer.Downloads.Count == 0 && !landing.Stalled
                   && changes is { None: true, NotCompared.Count: 0 } && IsToChangeSomething(request.Action, captured.Snapshot.Focused)
                ? new PageLook(PageLookReason.NothingChanged)
                : null
        };
    }

    // The keyboard gone to a field is what a click on one is for.
    private static bool IsToChangeSomething(WebActionType action, SnapshotNode? focused) =>
        action is WebActionType.Click or WebActionType.Hold or WebActionType.Drag
        && focused?.Role is not ("textbox" or "searchbox" or "combobox" or "spinbutton");

    // The page an action came to stand on, told from its start: with what it says, and what stands in its place.
    private async Task<WebActionResult> AnswerFromLandingAsync(string sessionId, TabWorkContext ctx, Landing landing)
    {
        var (captured, _) = await CaptureNumberedAsync(ctx);
        var answer = await AnswerAsync(sessionId, ctx, landing, captured.Snapshot.Text);
        return landing.Navigated
            ? answer with
            {
                Look = landing.Wall is null ? await PageLooks.OfAsync(ctx.Page, captured.Snapshot) : null,
                PageText = await OpeningOfAsync(ctx.Page),
                HttpStatus = landing.HttpStatus,
                Wall = landing.Wall
            }
            : answer;
    }

    // How a page a gesture led to begins, read as a browse of it is, so reading it takes no second call. Null for one
    // on its way somewhere else again: the snapshot and the address still answer.
    private static async Task<PageOpening?> OpeningOfAsync(BoundedPage page) =>
        await PageCopy.OfAsync(page).IfBetweenDocumentsAsync("") is { Length: > 0 } html
            ? HtmlProcessor.OpeningOf(html, AddressOf(page))
            : null;

    private async Task<WebActionResult> AnswerAsync(
        string sessionId, TabWorkContext ctx, Landing landing, string told) =>
        new(sessionId, WebActionStatus.Success, ctx.Page.Url, landing.Navigated, told, null)
        {
            Note = landing.Stalled ? StalledNavigationNote : null,
            AsPerson = IsAPersons(ctx),
            Dialogs = ctx.TakeDialogs(),
            Downloads = await ctx.TakeDownloadsAsync()
        };

    // The page a gesture is about to be done on. preserveRefs: a locator depends on the data-ref attributes a capture
    // would clear.
    private async Task<PageReading> PageBeforeAsync(BoundedPage page, BoundedFrame actedIn) =>
        await ReadingAsync(page, (await _snapshotService.CaptureAsync(page, preserveRefs: true)).Snapshot, actedIn);

    // With the words of the document the gesture's element is in, beside the page's own.
    private static async Task<PageReading> ReadingAsync(BoundedPage page, PageSnapshot tree, BoundedFrame actedIn) =>
        new(tree, await AccessibilitySnapshotService.VisibleTextAsync(page, actedIn));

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
            arrival.Answered(await ctx.Page.Playwright.GoBackAsync(new()
            {
                WaitUntil = WaitUntilState.Commit,
                Timeout = (float)_gestureNavigationDeadline.TotalMilliseconds
            }));
        }
        catch (TimeoutException)
        {
            arrival.GiveUp();
        }

        return await AnswerFromLandingAsync(sessionId, ctx, await arrival.SettleAsync(ct));
    }
}