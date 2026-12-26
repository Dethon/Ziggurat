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
                    request.SessionId, StampPolicy.Restamp(RefNamespace.Element),
                    ctx => ExecuteBackAsync(request, ctx), ct),
                { Ref: null or "" } => await _sessions.OnCurrentTabAsync(
                    request.SessionId, StampPolicy.AugmentUnlessNavigated(RefNamespace.Element),
                    ctx => ExecutePageGestureAsync(request, ctx, ct), ct),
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
        PageBefore? before = null;
        return await _sessions.OnRefAsync(
            request.SessionId, request.Ref!,
            StampPolicy.AugmentUnlessNavigated(RefNamespace.Element),
            act: async ctx =>
            {
                var acted = await ActOnElementAsync(request, ctx, ct);
                before = acted.Before;
                return acted.ShortCircuit is { Status: WebActionStatus.ElementNotFound } gone
                    ? await WithWhatIsNewAsync(gone, ctx)
                    : acted.ShortCircuit;
            },
            answer: ctx => AnswerFromActedTabAsync(request, ctx, before!),
            popup: new PopupAnswer<WebActionResult>(
                StampPolicy.Restamp(RefNamespace.Element),
                ctx => AnswerFromPopupAsync(request.SessionId, ctx)),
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

    private async Task<WebActionResult> AnswerFromActedTabAsync(
        WebActionRequest request, TabWorkContext ctx, PageBefore before)
    {
        var page = ctx.Page;
        // A move within the page (a fragment) is the same page, and its diff says what the move showed.
        var navigationOccurred = ctx.DocumentReplaced is true
                                 || WithoutFragment(page.Url) != WithoutFragment(ctx.UrlBefore);
        var wall = ctx.DocumentReplaced is true ? await PastTheWallAsync(ctx) : null;

        var after = await CaptureNumberedAsync(request.SessionId, ctx, null);

        // A diff of a new page would repeat all of it as removed and added.
        var onRef = !string.IsNullOrEmpty(request.Ref);
        var gesture = (onRef, request.Value) switch
        {
            (true, _) => $"{request.Action} on {request.Ref}",
            _ when request.Point is { } point => At(request, point),
            (false, { Length: > 0 } value) => $"{request.Action} {value} on the page",
            _ => $"{request.Action} on the page"
        };
        var snapshot = navigationOccurred
            ? after
            : BuildSnapshotDiff(
                before, after, TextLines(await _snapshotService.VisibleTextAsync(page, before.ActedIn)),
                onRef ? request.Ref : null, gesture);
        var dialogs = ctx.TakeDialogs();
        var downloads = await ctx.TakeDownloadsAsync();
        var look = navigationOccurred switch
        {
            true => wall is null ? await PageLooks.OfAsync(page, after) : null,
            false => dialogs.Count == 0 && downloads.Count == 0 && !ctx.NavigationStalled
                     && ShouldHaveChanged(request.Action, snapshot, after)
                ? new PageLook(PageLookReason.NothingChanged)
                : null
        };

        return new WebActionResult(request.SessionId, WebActionStatus.Success,
            page.Url, navigationOccurred, snapshot, null)
        {
            Note = ctx.NavigationStalled ? StalledNavigationNote : null,
            Look = look,
            AsPerson = IsAPersons(ctx),
            Dialogs = dialogs,
            Downloads = downloads,
            PageText = navigationOccurred ? await PageOpenings.OfAsync(page) : null,
            // Of the document, so a move within one (pushState) has none of its own to tell.
            HttpStatus = ctx.DocumentReplaced is true ? await SettledStatusAsync(page, null) : null,
            Wall = wall
        };
    }

    // The check standing in the page's place, once one that clears itself had its time.
    private async Task<BotWall?> PastTheWallAsync(TabWorkContext ctx)
    {
        var (wall, cleared) = await BotWalls.SettleAsync(ctx.Page, BotWalls.Patience, _sessions.Time, CancellationToken.None);
        if (cleared)
        {
            await WaitForReadyStateAsync(ctx.Page);
            await WaitForDomStabilityAsync(ctx.Page);
        }

        return wall;
    }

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

    private static string WithoutFragment(string url) => url.Split('#', 2)[0];

    private bool IsAPersons(TabWorkContext ctx) => !ReferenceEquals(ctx.Context, _anonymous);

    private async Task<WebActionResult> AnswerFromPopupAsync(string sessionId, TabWorkContext ctx)
    {
        try
        {
            await ctx.Page.WaitForLoadStateAsync(LoadState.DOMContentLoaded,
                new() { Timeout = 10_000 });
        }
        catch (Exception ex) when (ex is TimeoutException or PlaywrightException)
        {
            // A slow popup still answers with whatever has rendered; the snapshot says the rest.
        }

        var wall = await PastTheWallAsync(ctx);
        var snapshot = await CaptureNumberedAsync(sessionId, ctx, null);
        ctx.LeftByAction = true;

        return new WebActionResult(sessionId, WebActionStatus.Success,
            ctx.Page.Url, true, snapshot, null)
        {
            Look = wall is null ? await PageLooks.OfAsync(ctx.Page, snapshot) : null,
            AsPerson = IsAPersons(ctx),
            Dialogs = ctx.TakeDialogs(),
            Downloads = await ctx.TakeDownloadsAsync(),
            PageText = await PageOpenings.OfAsync(ctx.Page),
            HttpStatus = await SettledStatusAsync(ctx.Page, null),
            Wall = wall
        };
    }

    private async Task<WebActionResult> ExecuteBackAsync(WebActionRequest request, TabWorkContext ctx)
    {
        var page = ctx.Page;
        ctx.LeftByAction = true;
        await page.GoBackAsync(new() { WaitUntil = WaitUntilState.DOMContentLoaded });

        // A back with no history leaves the URL unmoved, so the tab's other refs stay; the restamp still
        // renumbers the elements.
        var snapshot = await CaptureNumberedAsync(request.SessionId, ctx, null);

        return new WebActionResult(request.SessionId, WebActionStatus.Success,
            page.Url, page.Url != ctx.UrlBefore, snapshot, null)
        { AsPerson = IsAPersons(ctx), Dialogs = ctx.TakeDialogs() };
    }
}