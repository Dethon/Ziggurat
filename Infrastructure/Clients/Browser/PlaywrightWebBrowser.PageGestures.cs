using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// web_action on the page itself: a key, a scroll, a wait, or a point on the screen no ref names.
public partial class PlaywrightWebBrowser
{
    // A gesture on the page rather than on one thing in it: a key, a scroll, a wait. Answered like any other,
    // by what it changed or by the window it opened.
    private async Task<TabOutcome<WebActionResult>> ExecutePageGestureAsync(
        WebActionRequest request, CancellationToken ct)
    {
        PageActOutcome? acted = null;
        return await _sessions.OnCurrentTabAsync(
            request.SessionId,
            StampPolicy.AugmentUnlessNavigated(RefNamespace.Element),
            act: async ctx => (acted = await ActOnPageAsync(request, ctx, ct)).ShortCircuit,
            answer: async ctx => await NotedAsync(request, acted!, await AnswerFromActedTabAsync(request, ctx, acted!.Before!, acted.Landing!)),
            popup: new PopupAnswer<WebActionResult>(
                StampPolicy.Restamp(RefNamespace.Element),
                async ctx => await NotedAsync(request, acted!, await AnswerFromPopupAsync(request.SessionId, ctx, ct))),
            ct);
    }

    // A non-null ShortCircuit is a refusal decided before or during the act. Hit is what stood at the point acted on.
    private sealed record PageActOutcome(
        WebActionResult? ShortCircuit, PageBefore? Before = null, Landing? Landing = null, string? Note = null,
        UnderPoint? Hit = null)
    {
        public static implicit operator PageActOutcome(WebActionResult refusal) => new(refusal);
    }

    private static async Task<WebActionResult> NotedAsync(WebActionRequest request, PageActOutcome acted, WebActionResult answer)
    {
        // What stood at the point is asked for again once the answer numbered the page: what no snapshot had
        // listed has its ref now.
        var note = acted.Hit is { } hit && request.Point is { } at
            ? $"{At(request, at)}, which {(request.EndPoint is null ? "is" : "started")} on {await hit.NameAsync()}."
            : acted.Note;
        return note is null ? answer : answer with { Note = answer.Note is null ? note : $"{note} {answer.Note}" };
    }

    private async Task<PageActOutcome> ActOnPageAsync(WebActionRequest request, TabWorkContext ctx, CancellationToken ct)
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

        if (request.Action == WebActionType.Hold && GestureValues.HoldMs(request.Value) is null)
        {
            return GestureValues.NotAHold(request, page);
        }

        var before = await PageBeforeAsync(page, request.SessionId, page.MainFrame);
        using var watch = new GestureWatch(page, ctx.Context);
        using var arrival = await PageArrival.FromKnownPageAsync(ctx, _gestureNavigationDeadline);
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
                    return ScreenPoints.OffTheScreen(request, page, point);
                }

                if (request.EndPoint is { } to && !ScreenPoints.IsOnScreen(page, to))
                {
                    return ScreenPoints.OffTheScreen(request, page, to);
                }

                hit = under;
                await page.Mouse.MoveAsync(point.X, point.Y);
                if (request.EndPoint is { } end)
                {
                    await ScreenPoints.DragFromHereAsync(page, end);
                }
                else if (request.Action != WebActionType.Hover)
                {
                    await page.Mouse.ClickAsync(point.X, point.Y,
                        new() { Delay = request.Action == WebActionType.Hold ? GestureValues.HoldMs(request.Value) : null });
                }

                break;
            case WebActionType.Press:
                try
                {
                    await page.Keyboard.PressAsync(request.Value ?? "Enter");
                }
                catch (PlaywrightException ex) when (GestureValues.IsNotAKey(ex))
                {
                    return GestureValues.NotAKey(request, page);
                }

                break;
            case WebActionType.Scroll:
                if (await PageScroll.PageAsync(page, request.Value) is not { } stands)
                {
                    return GestureValues.Unscrollable(request, page);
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
                await PageSettling.StillAsync(page, ct);
                break;
        }

        var landing = await SettleAfterGestureAsync(
            request, ctx, arrival, watch, null,
            new AccessibilitySnapshotService.RefTarget(page.MainFrame, page.Locator("body"), "body"), ct);

        return new PageActOutcome(null, before, landing, note, hit);
    }

    private static string At(WebActionRequest request, PagePoint point) => request.EndPoint is { } end
        ? $"{request.Action} from {point.X},{point.Y} to {end.X},{end.Y}"
        : $"{request.Action} at {point.X},{point.Y}";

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
}