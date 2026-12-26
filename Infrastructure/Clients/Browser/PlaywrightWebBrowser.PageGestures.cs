using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// web_action without a ref: aimed at a point of the screen, for what no ref names, or at the page itself for a key, a
// scroll or a wait.
public partial class PlaywrightWebBrowser
{
    // A drag from a point ends at one: a ref to end at is a drag from a ref.
    private static bool IsAtAPoint(WebActionRequest request) =>
        !IsOnRef(request) && request.Point is not null
        && (request.Action is WebActionType.Click or WebActionType.Hover or WebActionType.Hold
            || request is { Action: WebActionType.Drag, EndPoint: not null });

    private static async Task<(Aim? Aim, WebActionResult? Refusal)> AimAtPointAsync(WebActionRequest request, IPage page)
    {
        var point = request.Point!;
        if (request.Action == WebActionType.Hold && GestureValues.HoldMs(request.Value) is null)
        {
            return (null, GestureValues.NotAHold(request, page));
        }

        if (await UnderPoint.AtAsync(page, point) is not { } under)
        {
            return (null, ScreenPoints.OffTheScreen(request, page, point));
        }

        if (request.EndPoint is { } end && !ScreenPoints.IsOnScreen(page, end))
        {
            return (null, ScreenPoints.OffTheScreen(request, page, end));
        }

        return (new Aim(under.Frame, () => DoAtPointAsync(request, page, point))
        {
            AroundAsync = under.AroundAsync,
            // What stood at the point is asked for again once the answer numbered the page: what no snapshot had
            // listed has its ref now.
            NoteAsync = async () =>
                $"{At(request, point)}, which {(request.EndPoint is null ? "is" : "started")} on {await under.NameAsync()}."
        }, null);
    }

    private static async Task<WebActionResult?> DoAtPointAsync(WebActionRequest request, IPage page, PagePoint point)
    {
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

        return null;
    }

    private Aim AimAtThePage(WebActionRequest request, TabWorkContext ctx, CancellationToken ct)
    {
        string? note = null;
        return new Aim(ctx.Page.MainFrame, async () =>
        {
            (note, var refusal) = await DoToThePageAsync(request, ctx, ct);
            return refusal;
        })
        {
            NoteAsync = () => Task.FromResult(note)
        };
    }

    private async Task<(string? Note, WebActionResult? Refusal)> DoToThePageAsync(
        WebActionRequest request, TabWorkContext ctx, CancellationToken ct)
    {
        var page = ctx.Page;
        switch (request.Action)
        {
            case WebActionType.Press:
                try
                {
                    await page.Keyboard.PressAsync(request.Value ?? "Enter");
                    return default;
                }
                catch (PlaywrightException ex) when (GestureValues.IsNotAKey(ex))
                {
                    return (null, GestureValues.NotAKey(request, page));
                }

            case WebActionType.Scroll:
                return await PageScroll.PageAsync(page, request.Value) is { } stands
                    ? (stands, null)
                    : (null, GestureValues.Unscrollable(request, page));
            case WebActionType.Wait when request.Value is { Length: > 0 } words:
                if (await SaysWithinAsync(page, words, TimeSpan.Zero, ct))
                {
                    return ($"The page already said \"{words}\" when this began, so nothing was waited for: if what you "
                            + "need is still coming, wait for words only it will have.", null);
                }

                return await SaysWithinAsync(page, words, request.WaitLimit, ct)
                    ? default
                    : (null, new WebActionResult(request.SessionId, WebActionStatus.Timeout,
                        page.Url, false, null,
                        $"The page has not said \"{words}\" in {request.WaitLimit.TotalSeconds:0} seconds.")
                    {
                        Hint = "Call web_snapshot to see what it says instead; the words may differ, or what "
                               + "they wait on may not have happened.",
                        Dialogs = ctx.TakeDialogs()
                    });
            default:
                await PageSettling.StillAsync(page, ct);
                return default;
        }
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