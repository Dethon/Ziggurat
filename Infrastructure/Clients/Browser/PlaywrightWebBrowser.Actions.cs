using System.Globalization;
using System.Text.Json;
using Domain.Contracts;
using Domain.Tools.Web.Vfs;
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
                    request.SessionId, WebActionStatus.Error,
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

    // How long a gesture waits for its element to be ready (shown, enabled, still, uncovered). A cover that
    // has not lifted by then is not a page still loading, and what blocks it is said rather than waited on:
    // the context's 15 s was all dead wait before "Operation timed out."
    private const float GestureTimeoutMs = 5_000;

    // A non-null ShortCircuit is a refusal decided before or during the act; null, the answer phase decides.
    private sealed record ElementActOutcome(WebActionResult? ShortCircuit, PageBefore? Before);

    private async Task<ElementActOutcome> ActOnElementAsync(
        WebActionRequest request, TabWorkContext ctx, CancellationToken ct)
    {
        var page = ctx.Page;
        try
        {
            var target = await AccessibilitySnapshotService.FindRefAsync(page, request.Ref!);
            var locator = target.Locator;
            try
            {
                await locator.WaitForAsync(
                    new()
                    {
                        State = WaitForSelectorState.Visible,
                        Timeout = BrowserSessionManager.RefResolutionTimeoutMs
                    });
            }
            catch (TimeoutException)
            {
                // Stale, not slow: no extra waiting brings it back, so fail fast and name the recovery.
                return new ElementActOutcome(new WebActionResult(
                    request.SessionId, WebActionStatus.ElementNotFound,
                    page.Url, false, null,
                    $"Element {request.Ref} is no longer on the page — the page has changed since the " +
                    "snapshot was taken."), null);
            }

            var endTarget = request is { Action: WebActionType.Drag, EndRef: { Length: > 0 } endRef }
                ? await AccessibilitySnapshotService.FindRefAsync(page, endRef)
                : null;
            if (await ReusedAsync((request.Ref!, target), (request.EndRef, endTarget)) is { } reused)
            {
                return new ElementActOutcome(new WebActionResult(
                    request.SessionId, WebActionStatus.ElementNotFound,
                    page.Url, false, null,
                    $"Element {reused} is another item's now: the page drew its list again in the same places. "
                    + "Nothing was done."), null);
            }

            var before = await PageBeforeAsync(page, request.SessionId, target.Frame);
            var nearbyBefore = request.Action is WebActionType.Click or WebActionType.Hold
                ? await GetNearbyHtmlAsync(target)
                : null;

            // Listening before the gesture: a watch begun after it races the navigation.
            using var watch = new GestureWatch(page);
            await MarkDocumentAsync(page);

            if (request.AcceptDialog)
            {
                ctx.AcceptDialogs(request.Value);
            }

            // Before the gesture: one that navigated and then timed out still left a page nobody has read.
            ctx.LeftByAction = true;
            switch (request.Action)
            {
                case WebActionType.Click:
                    try
                    {
                        await locator.ClickAsync(new() { Force = request.Force, Timeout = GestureTimeoutMs });
                    }
                    catch (TimeoutException) when (watch.Navigation.InFlight)
                    {
                        // The click landed: it is the page it asked for that has not answered, which the
                        // settle waits out. Told as a blocked element, the next move was a forced click.
                    }

                    break;
                case WebActionType.Hold:
                    if (HoldMs(request.Value) is not { } heldMs)
                    {
                        return new ElementActOutcome(NotAHold(request, page), null);
                    }

                    await locator.ClickAsync(new() { Delay = heldMs, Timeout = GestureTimeoutMs + heldMs });
                    break;
                case WebActionType.Type:
                    await locator.ClearAsync(new() { Timeout = GestureTimeoutMs });
                    await locator.PressSequentiallyAsync(request.Value ?? "", new() { Delay = 50 });
                    break;
                case WebActionType.Fill:
                    await locator.FillAsync(request.Value ?? "", new() { Timeout = GestureTimeoutMs });
                    break;
                case WebActionType.Select:
                    await locator.SelectOptionAsync(request.Value ?? "", new() { Timeout = GestureTimeoutMs });
                    break;
                case WebActionType.Press:
                    try
                    {
                        await locator.PressAsync(request.Value ?? "Enter", new() { Timeout = GestureTimeoutMs });
                    }
                    catch (PlaywrightException ex) when (IsNotAKey(ex))
                    {
                        return new ElementActOutcome(NotAKey(request, page), null);
                    }

                    break;
                case WebActionType.Clear:
                    await locator.ClearAsync(new() { Timeout = GestureTimeoutMs });
                    break;
                case WebActionType.Hover:
                    await locator.HoverAsync(new() { Timeout = GestureTimeoutMs });
                    break;
                case WebActionType.Focus:
                    await locator.FocusAsync(new() { Timeout = GestureTimeoutMs });
                    break;
                case WebActionType.Scroll:
                    await locator.ScrollIntoViewIfNeededAsync(new() { Timeout = GestureTimeoutMs });
                    if (string.IsNullOrWhiteSpace(request.Value))
                    {
                        break;
                    }

                    if (WheelTurn(request.Value) is not { } turn)
                    {
                        return new ElementActOutcome(new WebActionResult(
                            request.SessionId, WebActionStatus.InvalidRequest, page.Url, false, null,
                            $"'{request.Value}' is not a way to scroll an element: with a ref, scroll takes down or up "
                            + "(the pane the element is in), or no value to bring it into view. An end is the page's."), null);
                    }

                    // The wheel turns whatever scrolls under the pointer, which is the pane the element is in.
                    await locator.HoverAsync(new() { Timeout = GestureTimeoutMs });
                    await page.Mouse.WheelAsync(0, turn * PaneWheelPx);
                    break;
                case WebActionType.Upload:
                    if (await GiveFilesAsync(request, page, target) is { } refusal)
                    {
                        return new ElementActOutcome(refusal, null);
                    }

                    break;
                case WebActionType.Drag when request.EndPoint is { } end:
                    if (!IsOnScreen(page, end))
                    {
                        return new ElementActOutcome(OffTheScreen(request, page, end), null);
                    }

                    if (!await IsShownOnScreenAsync(page, locator))
                    {
                        return new ElementActOutcome(new WebActionResult(
                            request.SessionId, WebActionStatus.InvalidRequest, page.Url, false, null,
                            $"{request.Ref} is not on the screen the point is of, and bringing it there would move the "
                            + "point: scroll to it, then take a screenshot and read the point off that."), null);
                    }

                    await locator.HoverAsync(new() { Timeout = GestureTimeoutMs });
                    await DragFromHereAsync(page, end);
                    break;
                case WebActionType.Drag:
                    if (endTarget is null)
                    {
                        return new ElementActOutcome(new WebActionResult(
                            request.SessionId, WebActionStatus.InvalidRequest,
                            page.Url, false, null, "A drag ends at endRef, or at the point toX, toY."), null);
                    }

                    await locator.DragToAsync(
                        endTarget.Locator,
                        new() { Timeout = GestureTimeoutMs });
                    break;
                default:
                    return new ElementActOutcome(new WebActionResult(
                        request.SessionId, WebActionStatus.InvalidRequest,
                        page.Url, false, null,
                        $"{request.Action} is done to the page, not to an element: leave ref out."), null);
            }

            await SettleAfterGestureAsync(request, ctx, watch, nearbyBefore, target, ct);

            return new ElementActOutcome(null, before);
        }
        catch (Exception ex) when (BrowserSessionManager.IsConnectionClosed(ex))
        {
            // The module tells this tab's death apart from the connection's.
            throw;
        }
        catch (TimeoutException)
        {
            var block = await GestureBlock.DescribeAsync(
                await AccessibilitySnapshotService.FindRefAsync(page, request.Ref!), request.Ref!);
            return new ElementActOutcome(new WebActionResult(
                request.SessionId, block.Status,
                page.Url, false, null, block.Message)
            { Hint = block.Hint, Dialogs = ctx.TakeDialogs() }, null);
        }
        catch (PlaywrightException ex)
        {
            var status = ex.Message.Contains("not found") || ex.Message.Contains("no element")
                ? WebActionStatus.ElementNotFound
                : WebActionStatus.Error;
            return new ElementActOutcome(new WebActionResult(
                request.SessionId, status,
                page.Url, false, null, ex.Message), null);
        }
    }

    // The first of the refs an action names that came to stand for another item, or null.
    private static async Task<string?> ReusedAsync(
        params (string? Ref, AccessibilitySnapshotService.RefTarget? Target)[] named)
    {
        foreach (var (@ref, target) in named)
        {
            if (target is not null && await AccessibilitySnapshotService.IsReusedAsync(target, @ref!))
            {
                return @ref;
            }
        }

        return null;
    }

    private const string StalledNavigationNote =
        "The page this led to has not answered, so what is listed is the page as it still stands. The site may be "
        + "slow or down: do not repeat the action; browse the address again later, or use another source.";

    private const int ChooserTimeoutMs = 5000;

    // Gives the element the files the call names. They are the conversation's own (/web) or the call is
    // refused before the page is touched: a file of another mount is brought there by the agent as it sends
    // the call (WebActionTool.UploadedFiles), so whatever is not there is no file of the session's.
    private async Task<WebActionResult?> GiveFilesAsync(
        WebActionRequest request, IPage page, AccessibilitySnapshotService.RefTarget target)
    {
        if (_sessions.Files.AreaOf(request.SessionId) is not { } area)
        {
            return refused("This browser keeps no files, so it has none to give a page.");
        }

        var named = (request.Value ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (named.Length == 0)
        {
            return refused("upload takes in value the path of a file, or several, one a line.");
        }

        var found = named.Select(spelled => (Spelled: spelled, OnDisk: area.Resolve(spelled))).ToList();
        if (found.Where(file => file.OnDisk is null).Select(file => file.Spelled).ToList() is { Count: > 0 } missing)
        {
            return refused(
                $"{string.Join(", ", missing)} {(missing.Count == 1 ? "is not a file" : "are not files")} in "
                + $"{WebFileAreas.MountPoint} or on another mount of this conversation. Name a file by its whole path, "
                + "from its mount, as the file tools give it.");
        }

        var files = found.Select(file => file.OnDisk!).ToList();
        // "field" for a file field that takes one, "fields" for one that takes several, else "".
        var field = await target.Locator.EvaluateAsync<string>(
            "el => el.matches('input[type=file]') ? (el.multiple ? 'fields' : 'field') : ''");
        if (field.Length > 0)
        {
            if (files.Count > 1 && field == "field")
            {
                return takesOne();
            }

            await target.Locator.SetInputFilesAsync(files, new() { Timeout = GestureTimeoutMs });
            return null;
        }

        // Most sites hide the field and show a button of their own: the chooser its click opens takes the files.
        var asked = page.WaitForFileChooserAsync(new() { Timeout = ChooserTimeoutMs });
        try
        {
            await target.Locator.ClickAsync(new() { Force = request.Force, Timeout = GestureTimeoutMs });
        }
        catch
        {
            // The click is what failed and what is told; the wait it leaves behind is not to go unobserved.
            _ = asked.ContinueWith(
                left => left.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            throw;
        }

        IFileChooser chooser;
        try
        {
            chooser = await asked;
        }
        catch (TimeoutException)
        {
            return refused(
                $"{request.Ref} was clicked and asked for no file, so it is not where this page takes one. "
                + "Call web_snapshot to see what the click did; a file field is listed with [type=file].");
        }

        if (files.Count > 1 && !chooser.IsMultiple)
        {
            return takesOne();
        }

        await chooser.SetFilesAsync(files);
        return null;

        WebActionResult refused(string why) => new(
            request.SessionId, WebActionStatus.InvalidRequest, page.Url, false, null, why);

        WebActionResult takesOne() => refused($"{request.Ref} takes one file, and {files.Count} were named.");
    }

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
            PageText = navigationOccurred ? await PageOpeningAsync(page) : null,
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

    // A gesture on the page rather than on one thing in it: a key, a scroll, a wait. Answered like any other,
    // by what it changed.
    private async Task<WebActionResult> ExecutePageGestureAsync(
        WebActionRequest request, TabWorkContext ctx, CancellationToken ct)
    {
        var page = ctx.Page;
        var atAPoint = request.Point is not null && request.Action switch
        {
            WebActionType.Click or WebActionType.Hover or WebActionType.Hold => true,
            WebActionType.Drag => request.EndPoint is not null,
            _ => false
        };
        if (!atAPoint && request.Action is not (WebActionType.Press or WebActionType.Scroll or WebActionType.Wait))
        {
            return new WebActionResult(request.SessionId, WebActionStatus.InvalidRequest,
                page.Url, false, null, $"ref is required for {request.Action} action.");
        }

        if (request.Action == WebActionType.Hold && HoldMs(request.Value) is null)
        {
            return NotAHold(request, page);
        }

        var before = await PageBeforeAsync(page, request.SessionId, page.MainFrame);
        using var watch = new GestureWatch(page);
        await MarkDocumentAsync(page);
        if (request.AcceptDialog)
        {
            ctx.AcceptDialogs(null);
        }

        ctx.LeftByAction = true;
        string? note = null;
        UnderPoint? hit = null;
        switch (request.Action)
        {
            case WebActionType.Click or WebActionType.Hover or WebActionType.Hold or WebActionType.Drag
                when request.Point is { } point:
                if (await UnderPoint.AtAsync(page, point) is not { } under)
                {
                    return OffTheScreen(request, page, point);
                }

                if (request.EndPoint is { } to && !IsOnScreen(page, to))
                {
                    return OffTheScreen(request, page, to);
                }

                hit = under;
                await page.Mouse.MoveAsync(point.X, point.Y);
                if (request.EndPoint is { } end)
                {
                    await DragFromHereAsync(page, end);
                }
                else if (request.Action != WebActionType.Hover)
                {
                    await page.Mouse.ClickAsync(point.X, point.Y,
                        new() { Delay = request.Action == WebActionType.Hold ? HoldMs(request.Value) : null });
                }

                break;
            case WebActionType.Press:
                try
                {
                    await page.Keyboard.PressAsync(request.Value ?? "Enter");
                }
                catch (PlaywrightException ex) when (IsNotAKey(ex))
                {
                    return NotAKey(request, page);
                }

                break;
            case WebActionType.Scroll:
                if (await ScrollPageAsync(page, request.Value) is not { } stands)
                {
                    return Unscrollable(request, page);
                }

                note = stands;
                break;
            case WebActionType.Wait when request.Value is { Length: > 0 } words:
                if (await SaysWithinAsync(page, words, TimeSpan.Zero, ct))
                {
                    note = $"The page already said \"{words}\" when this began, so nothing was waited for: if what you "
                           + "need is still coming, wait for words only it will have.";
                }
                else if (!await SaysWithinAsync(page, words, request.WaitLimit, ct))
                {
                    return new WebActionResult(request.SessionId, WebActionStatus.Timeout,
                        page.Url, false, null,
                        $"The page has not said \"{words}\" in {request.WaitLimit.TotalSeconds:0} seconds.")
                    {
                        Hint = "Call web_snapshot to see what it says instead; the words may differ, or what "
                               + "they wait on may not have happened.",
                        Dialogs = ctx.TakeDialogs()
                    };
                }

                break;
            default:
                await WaitForDomStabilityAsync(page, ct);
                break;
        }

        await SettleAfterGestureAsync(
            request, ctx, watch, null,
            new AccessibilitySnapshotService.RefTarget(page.MainFrame, page.Locator("body"), "body"), ct);

        var answer = await AnswerFromActedTabAsync(request, ctx, before);
        if (hit is not null && request.Point is { } at)
        {
            // Asked again once the answer numbered the page: what no snapshot had listed has its ref now.
            note = $"{At(request, at)}, which {(request.EndPoint is null ? "is" : "started")} on {await hit.NameAsync()}.";
        }

        return note is null ? answer : answer with { Note = answer.Note is null ? note : $"{note} {answer.Note}" };
    }

    private static string At(WebActionRequest request, PagePoint point) => request.EndPoint is { } end
        ? $"{request.Action} from {point.X},{point.Y} to {end.X},{end.Y}"
        : $"{request.Action} at {point.X},{point.Y}";

    private static bool IsOnScreen(IPage page, PagePoint point) =>
        point is { X: >= 0, Y: >= 0 }
        && (page.ViewportSize is not { } screen || (point.X < screen.Width && point.Y < screen.Height));

    private static async Task<bool> IsShownOnScreenAsync(IPage page, ILocator locator) =>
        await locator.BoundingBoxAsync() is { } box
        && IsOnScreen(page, new PagePoint((int)(box.X + box.Width / 2), (int)(box.Y + box.Height / 2)));

    private const int DragMoves = 20;

    // At rest before letting go, or a map takes the speed it was let go at and flies on. Let go whatever happens:
    // a button left down makes a drag of every later move.
    private static async Task DragFromHereAsync(IPage page, PagePoint end)
    {
        await page.Mouse.DownAsync();
        try
        {
            await page.Mouse.MoveAsync(end.X, end.Y, new() { Steps = DragMoves });
            await Task.Delay(150);
        }
        finally
        {
            await page.Mouse.UpAsync();
        }
    }

    private static WebActionResult OffTheScreen(WebActionRequest request, IPage page, PagePoint point) => new(
        request.SessionId, WebActionStatus.InvalidRequest, page.Url, false, null,
        $"{point.X},{point.Y} is not on the screen, which is {page.ViewportSize?.Width} by {page.ViewportSize?.Height}: a "
        + "point is counted in the screenshot's pixels from its top left.");

    private static bool IsNotAKey(PlaywrightException ex) =>
        ex.Message.Contains("Unknown key", StringComparison.OrdinalIgnoreCase);

    private static WebActionResult NotAKey(WebActionRequest request, IPage page) => new(
        request.SessionId, WebActionStatus.InvalidRequest, page.Url, false, null,
        $"'{request.Value}' is not a key. Keys are named as the keyboard names them: Enter, Escape, "
        + "Tab, ArrowDown, PageDown, a single character, or a chord such as Control+a.");

    private const double DefaultHoldSeconds = 3;
    private const double MaxHoldSeconds = 30;

    private static float? HoldMs(string? seconds) =>
        string.IsNullOrWhiteSpace(seconds) ? (float)(DefaultHoldSeconds * 1000)
        : double.TryParse(seconds, NumberStyles.Float, CultureInfo.InvariantCulture, out var held)
          && held is > 0 and <= MaxHoldSeconds ? (float)(held * 1000)
        : null;

    private static WebActionResult NotAHold(WebActionRequest request, IPage page) => new(
        request.SessionId, WebActionStatus.InvalidRequest, page.Url, false, null,
        $"'{request.Value}' is not a time to hold: value is the seconds, up to {MaxHoldSeconds:0}.");

    private static WebActionResult Unscrollable(WebActionRequest request, IPage page) => new(
        request.SessionId, WebActionStatus.InvalidRequest, page.Url, false, null,
        $"'{request.Value}' is not a way to scroll: down, up, top or bottom.");

    // A screen less a little, so the last lines of one are the first of the next.
    private const double ScreenShare = 0.85;
    private const int PaneWheelPx = 600;

    private static int? WheelTurn(string? direction) => direction?.Trim().ToLowerInvariant() switch
    {
        null or "" or "down" => 1,
        "up" => -1,
        _ => null
    };

    // Where the page stands after the scroll, or null for a direction that is none. A page whose body does
    // not scroll (an app that scrolls a pane of its own) is turned by the wheel, over its middle.
    private const string ScrollPageScript =
        """
        ([direction, share]) => {
            const root = document.scrollingElement || document.documentElement;
            const before = root.scrollTop;
            const screen = Math.round(innerHeight * share);
            const top = { down: before + screen, up: before - screen, top: 0, bottom: root.scrollHeight }[direction];
            if (top === undefined) return null;
            root.scrollTo({ top, behavior: 'instant' });
            return { moved: root.scrollTop !== before, at: Math.round(root.scrollTop),
                     end: Math.max(0, root.scrollHeight - innerHeight), width: innerWidth, height: innerHeight };
        }
        """;

    private static async Task<string?> ScrollPageAsync(IPage page, string? direction)
    {
        var asked = string.IsNullOrWhiteSpace(direction) ? "down" : direction.Trim().ToLowerInvariant();
        var stands = await page.EvaluateAsync<JsonElement?>(ScrollPageScript, new object[] { asked, ScreenShare });
        if (stands is not { ValueKind: JsonValueKind.Object } read)
        {
            return null;
        }

        var (at, end) = (read.GetProperty("at").GetInt32(), read.GetProperty("end").GetInt32());
        if (!read.GetProperty("moved").GetBoolean() && end == 0 && WheelTurn(asked) is { } turn)
        {
            var (width, height) = (read.GetProperty("width").GetInt32(), read.GetProperty("height").GetInt32());
            await page.Mouse.MoveAsync(width / 2f, height / 2f);
            await page.Mouse.WheelAsync(0, (float)(turn * height * ScreenShare));
            return "The page itself does not scroll; the wheel was turned over its middle.";
        }

        return (at, end) switch
        {
            (_, 0) => "The page is one screen: there is nothing to scroll to.",
            ( <= 0, _) => $"Scrolled to the top of {end} px.",
            _ when at >= end - 1 => $"Scrolled to the bottom ({end} px).",
            _ => $"Scrolled to {at} of {end} px."
        };
    }

    private static readonly TimeSpan _wordsPollInterval = TimeSpan.FromMilliseconds(300);

    private const string SaysScript =
        "(words) => !!document.body && document.body.innerText.toLowerCase().includes(words)";

    // In any document of the page: a booking widget's "Confirmed" is in its frame.
    private async Task<bool> SaysWithinAsync(IPage page, string words, TimeSpan limit, CancellationToken ct)
    {
        var sought = words.Trim().ToLowerInvariant();
        var began = _sessions.Time.GetTimestamp();
        while (true)
        {
            var said = await Task.WhenAll(page.Frames.Where(frame => !frame.IsDetached).Select(async frame =>
            {
                try
                {
                    return await frame.EvaluateAsync<bool>(SaysScript, sought);
                }
                catch (PlaywrightException ex) when (!IsConnectionClosed(ex))
                {
                    // Between two documents: asked again on the next round.
                    return false;
                }
            }));
            if (said.Any(yes => yes))
            {
                return true;
            }

            if (_sessions.Time.GetElapsedTime(began) >= limit)
            {
                return false;
            }

            await Task.Delay(_wordsPollInterval, _sessions.Time, ct);
        }
    }

    // The page's own part where it names one that says anything: a site's menus come first in its body and
    // would be all an opening held.
    private const string PageOpeningScript =
        """
        () => {
            const own = [...document.querySelectorAll('main, [role="main"]')]
                .map(el => el.innerText.trim()).find(text => text.length > 0);
            const text = own ?? (document.body ? document.body.innerText.trim() : '');
            return { title: document.title, text: text.replace(/\n{3,}/g, '\n\n') };
        }
        """;

    private static async Task<PageOpening?> PageOpeningAsync(IPage page)
    {
        try
        {
            var read = await page.EvaluateAsync<JsonElement>(PageOpeningScript);
            var text = read.GetProperty("text").GetString() ?? "";
            var title = read.GetProperty("title").GetString();
            if (text.Length <= PageOpening.MaxLength)
            {
                return new PageOpening(title, text, false);
            }

            // Cut between words, where there is a gap to cut at.
            var cut = text.LastIndexOfAny([' ', '\n'], PageOpening.MaxLength - 1);
            return new PageOpening(title, text[..(cut > PageOpening.MaxLength / 2 ? cut : PageOpening.MaxLength)], true);
        }
        catch (PlaywrightException ex) when (!IsConnectionClosed(ex))
        {
            // On its way somewhere else again: the snapshot and the address still answer.
            return null;
        }
    }

    private static string WithoutFragment(string url) => url.Split('#', 2)[0];

    private bool IsAPersons(TabWorkContext ctx) => !ReferenceEquals(ctx.Context, _anonymous);

    // For the answers a gesture's own requests are waiting on, past the watch on its element.
    private static readonly TimeSpan _gestureRequestGrace = TimeSpan.FromSeconds(5);

    private const string DocumentMark = "__zigguratActedOn";

    // An expando dies with its document, which a form posting to its own address replaces under one url.
    // What the page said of leaving before the gesture is not the gesture's doing, and is unsaid here.
    private static Task MarkDocumentAsync(IPage page) =>
        page.EvaluateAsync($"() => {{ document.{DocumentMark} = true; document.__zigguratLeaving = false; }}");

    private static async Task<bool> IsNewDocumentAsync(IPage page)
    {
        try
        {
            return !await page.EvaluateAsync<bool>($"() => document.{DocumentMark} === true");
        }
        catch (PlaywrightException ex) when (!IsConnectionClosed(ex))
        {
            // Between two documents: the one that follows is new.
            return true;
        }
    }

    // What the gesture set going is waited out: the page around its element, the requests its script made,
    // the navigation either started, and the document that follows. A late load event is not (a posted and
    // redirected form's answer once waited 30 s on one).
    private async Task SettleAfterGestureAsync(
        WebActionRequest request, TabWorkContext ctx, GestureWatch watch, string? nearbyBefore,
        AccessibilitySnapshotService.RefTarget target, CancellationToken ct)
    {
        await SmartWaitAsync(target, request, ct);
        var asked = await FollowWhatItAskedAsync(ctx, watch, ct);

        // A click that opened a popup looks, from its own page, like one that did nothing, and so does one
        // whose request the browser has not told of yet: a site's first came over a second late.
        if (!HasLeft(ctx) && nearbyBefore is not null && await GetNearbyHtmlAsync(target) == nearbyBefore)
        {
            await ctx.WaitForPopupAsync(_popupGrace, asked ? null : watch.Asked);
            if (!asked)
            {
                await FollowWhatItAskedAsync(ctx, watch, ct);
            }
        }

        if (HasLeft(ctx))
        {
            await WaitForReadyStateAsync(ctx.Page);

            // A confirmation the page's own script draws is read once it stops changing.
            await WaitForDomStabilityAsync(ctx.Page, ct);
        }
    }

    private static bool HasLeft(TabWorkContext ctx) => ctx.DocumentReplaced is true || ctx.Page.Url != ctx.UrlBefore;

    // The answers to what the gesture's page has asked, and where it goes with them. False where it has asked
    // nothing yet.
    private async Task<bool> FollowWhatItAskedAsync(TabWorkContext ctx, GestureWatch watch, CancellationToken ct)
    {
        var asked = await watch.RequestsAnsweredAsync(_gestureRequestGrace, _sessions.Time, ct);
        await FollowNavigationsAsync(ctx, watch.Navigation, ct);

        ctx.DocumentReplaced = await IsNewDocumentAsync(ctx.Page);
        if (asked && !HasLeft(ctx))
        {
            // The answer just arrived, and what the page's script does with it comes after: what it draws is
            // read once drawn, and where it then goes is followed.
            await WaitForDomStabilityAsync(ctx.Page, ct);
            await FollowNavigationsAsync(ctx, watch.Navigation, ct);
            ctx.DocumentReplaced = await IsNewDocumentAsync(ctx.Page);
        }

        return asked;
    }

    // Each document the page sends itself to, until it stays on one.
    private async Task FollowNavigationsAsync(TabWorkContext ctx, MainFrameNavigationWatch navigation, CancellationToken ct)
    {
        for (var followed = 0;
             !ctx.NavigationStalled && followed < MaxFollowedNavigations && await IsLeavingAsync(ctx.Page, navigation);
             followed++)
        {
            if (!await navigation.WaitAsync(_gestureNavigationDeadline, ct))
            {
                // Never answered: the page left standing is read, and nothing waits for it a second time.
                await UnsayLeavingAsync(ctx.Page);
                ctx.NavigationStalled = true;
                return;
            }

            await WaitForReadyStateAsync(ctx.Page);
        }
    }

    private static async Task SmartWaitAsync(
        AccessibilitySnapshotService.RefTarget target, WebActionRequest request, CancellationToken ct)
    {
        var (maxWaitMs, intervalMs) = request.Action switch
        {
            WebActionType.Type => (2000, 200),
            WebActionType.Click or WebActionType.Hold => (2000, 200),
            WebActionType.Focus => (2000, 200),
            WebActionType.Hover => (1000, 200),
            _ => (300, 300)
        };

        if (request.Ref is null || maxWaitMs <= intervalMs)
        {
            await Task.Delay(maxWaitMs, ct);
            return;
        }

        var previousHtml = await GetNearbyHtmlAsync(target);
        var elapsed = 0;
        while (elapsed < maxWaitMs)
        {
            await Task.Delay(intervalMs, ct);
            elapsed += intervalMs;
            var currentHtml = await GetNearbyHtmlAsync(target);
            if (currentHtml == previousHtml)
            {
                break;
            }

            previousHtml = currentHtml;
        }
    }

    // Empty for a page between two documents, a change like any other.
    private static async Task<string> GetNearbyHtmlAsync(AccessibilitySnapshotService.RefTarget target)
    {
        try
        {
            return await target.Frame.EvaluateAsync<string>(NearbyHtmlScript, target.Selector);
        }
        catch (PlaywrightException ex) when (!IsConnectionClosed(ex))
        {
            return "";
        }
    }

    private const string NearbyHtmlScript = $$"""
            (selector) => {
                {{RefScripts.Deep}}
                const el = findDeep(selector);
                if (!el) return '';
                const tags = ['FORM','SECTION','ARTICLE','MAIN','DIALOG','FIELDSET'];
                const roles = ['dialog','form','region','listbox','menu'];
                let container = el.parentElement;
                for (let i = 0; i < 4 && container; i++) {
                    if (tags.includes(container.tagName) ||
                        roles.includes(container.getAttribute('role'))) break;
                    container = container.parentElement;
                }
                return (container || el.parentElement || el).innerHTML.substring(0, 3000);
            }
        """;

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
            PageText = await PageOpeningAsync(ctx.Page),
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