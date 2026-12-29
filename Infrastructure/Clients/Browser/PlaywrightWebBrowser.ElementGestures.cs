using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// web_action aimed at the element a ref names: found, checked that it is still the one named, and gestured at.
public partial class PlaywrightWebBrowser
{
    // How long a gesture waits for its element to be ready (shown, enabled, still, uncovered). A cover that
    // has not lifted by then is not a page still loading, and what blocks it is said rather than waited on:
    // the context's 15 s was all dead wait before "Operation timed out."
    private readonly float _gestureTimeoutMs = (float)(gestureDeadline ?? TimeSpan.FromSeconds(5)).TotalMilliseconds;

    // Between two keys typed one by one, and what a key may take in all on a page that answers each.
    private const float KeyDelayMs = 50;
    private const float SlowestKeyMs = 250;

    private async Task<(Aim? Aim, WebActionResult? Refusal)> AimAtRefAsync(WebActionRequest request, TabWorkContext ctx)
    {
        var page = ctx.Page;
        var target = await AccessibilitySnapshotService.FindRefAsync(page, request.Ref!);
        try
        {
            await target.Locator.WaitForAsync(
                new()
                {
                    State = WaitForSelectorState.Visible,
                    Timeout = BrowserSessionManager.RefResolutionTimeoutMs
                });
        }
        catch (TimeoutException)
        {
            // Out of time is not gone: a page at work, or a browser on a loaded machine, answers late and is waited
            // for as long as any look at it is.
            if (!await target.Frame.IsVisibleAsync(target.Locator))
            {
                // Stale, not slow: no extra waiting brings it back, so fail fast and name the recovery.
                return (null, new WebActionResult(
                    request.SessionId, WebActionStatus.ElementNotFound,
                    page.Url, false, null,
                    $"Element {request.Ref} is no longer on the page — the page has changed since the " +
                    "snapshot was taken."));
            }
        }

        var endTarget = request is { Action: WebActionType.Drag, EndRef: { Length: > 0 } endRef }
            ? await AccessibilitySnapshotService.FindRefAsync(page, endRef)
            : null;
        if (await ReusedAsync((request.Ref!, target), (request.EndRef, endTarget)) is { } reused)
        {
            return (null, new WebActionResult(
                request.SessionId, WebActionStatus.ElementNotFound,
                page.Url, false, null,
                $"Element {reused} is another item's now: the page drew its list again in the same places. "
                + "Nothing was done."));
        }

        return (new Aim(target.Frame, () => DoToElementAsync(request, page, target, endTarget))
        {
            AroundAsync = () => Surroundings.OfAsync(target),
            WhyUnfitAsync = async () =>
                await GestureFit.MisfitAsync(await refNowAsync(), request) is { } unfit ? refused(unfit) : null,
            WhyBlockedAsync = async () =>
            {
                var now = await refNowAsync();
                return refused(await GestureFit.MisfitAsync(now, request) ?? await GestureBlock.DescribeAsync(now, request.Ref!));
            }
        }, null);

        Task<AccessibilitySnapshotService.RefTarget> refNowAsync() => AccessibilitySnapshotService.FindRefAsync(page, request.Ref!);

        WebActionResult refused(GestureBlock block) => Refused(request, page, block) with { Dialogs = ctx.TakeDialogs() };
    }

    private static WebActionResult Refused(WebActionRequest request, BoundedPage page, GestureBlock block) =>
        new(request.SessionId, block.Status, page.Url, false, null, block.Message) { Hint = block.Hint };

    // Does what the action names to its element, and answers a refusal where it can be done to none.
    private async Task<WebActionResult?> DoToElementAsync(
        WebActionRequest request, BoundedPage page,
        AccessibilitySnapshotService.RefTarget target, AccessibilitySnapshotService.RefTarget? endTarget)
    {
        // A date or a number field takes what it cannot read as nothing, and the gesture answered that it was done.
        var control = request.Action is WebActionType.Type or WebActionType.Fill
            ? await GestureFit.ControlAsync(target, request)
            : null;
        if (GestureFit.Misfit(control, request) is { Status: WebActionStatus.InvalidRequest } unfit)
        {
            return Refused(request, page, unfit);
        }

        var locator = target.Locator;
        switch (request.Action)
        {
            case WebActionType.Click:
                await locator.ClickAsync(new() { Force = request.Force, Timeout = _gestureTimeoutMs });
                break;
            case WebActionType.Hold:
                if (GestureValues.HoldMs(request.Value) is not { } heldMs)
                {
                    return GestureValues.NotAHold(request, page);
                }

                await locator.ClickAsync(new() { Delay = heldMs, Timeout = _gestureTimeoutMs + heldMs });
                break;
            case WebActionType.Type when control is not { IsSetWhole: true }:
                await locator.ClearAsync(new() { Timeout = _gestureTimeoutMs });
                if (control is { IsInParts: true })
                {
                    // Left at its last part, it would be typed on from there.
                    await locator.BlurAsync(new() { Timeout = _gestureTimeoutMs });
                }

                var text = request.Value ?? "";
                await locator.PressSequentiallyAsync(
                    text, new() { Delay = KeyDelayMs, Timeout = _gestureTimeoutMs + (text.Length * SlowestKeyMs) });
                if (control is { ReadsKeys: true }
                    && await GestureFit.ControlAsync(target, request) is { } typed
                    && GestureFit.Misread(typed, request) is { } misread)
                {
                    if (typed.Held == "")
                    {
                        // The part of it that it did read would stay in it.
                        await locator.ClearAsync(new() { Timeout = _gestureTimeoutMs });
                    }

                    return Refused(request, page, misread);
                }

                break;
            case WebActionType.Type or WebActionType.Fill:
                await locator.FillAsync(request.Value ?? "", new() { Timeout = _gestureTimeoutMs });
                break;
            case WebActionType.Select:
                await locator.SelectOptionAsync(request.Value ?? "", new() { Timeout = _gestureTimeoutMs });
                break;
            case WebActionType.Press:
                try
                {
                    await locator.PressAsync(request.Value ?? "Enter", new() { Timeout = _gestureTimeoutMs });
                }
                catch (PlaywrightException ex) when (GestureValues.IsNotAKey(ex))
                {
                    return GestureValues.NotAKey(request, page);
                }

                break;
            case WebActionType.Clear:
                await locator.ClearAsync(new() { Timeout = _gestureTimeoutMs });
                break;
            case WebActionType.Hover:
                await locator.HoverAsync(new() { Timeout = _gestureTimeoutMs });
                break;
            case WebActionType.Focus:
                await locator.FocusAsync(new() { Timeout = _gestureTimeoutMs });
                break;
            case WebActionType.Scroll:
                await locator.ScrollIntoViewIfNeededAsync(new() { Timeout = _gestureTimeoutMs });
                if (string.IsNullOrWhiteSpace(request.Value))
                {
                    break;
                }

                if (PageScroll.WheelTurn(request.Value) is not { } turn)
                {
                    return new WebActionResult(
                        request.SessionId, WebActionStatus.InvalidRequest, page.Url, false, null,
                        $"'{request.Value}' is not a way to scroll an element: with a ref, scroll takes down or up "
                        + "(the pane the element is in), or no value to bring it into view. An end is the page's.");
                }

                // The wheel turns whatever scrolls under the pointer, which is the pane the element is in.
                await locator.HoverAsync(new() { Timeout = _gestureTimeoutMs });
                await page.MouseAsync(mouse => mouse.WheelAsync(0, turn * PageScroll.PaneWheelPx));
                break;
            case WebActionType.Upload:
                if (await PageUploads.GiveAsync(
                        request, page, target, _sessions.Files.AreaOf(request.SessionId), _gestureTimeoutMs) is { } refusal)
                {
                    return refusal;
                }

                break;
            case WebActionType.Drag when request.EndPoint is { } end:
                if (!ScreenPoints.IsOnScreen(page, end))
                {
                    return ScreenPoints.OffTheScreen(request, page, end);
                }

                if (!await ScreenPoints.IsShownOnScreenAsync(page, target))
                {
                    return new WebActionResult(
                        request.SessionId, WebActionStatus.InvalidRequest, page.Url, false, null,
                        $"{request.Ref} is not on the screen the point is of, and bringing it there would move the "
                        + "point: scroll to it, then take a screenshot and read the point off that.");
                }

                await locator.HoverAsync(new() { Timeout = _gestureTimeoutMs });
                await page.MouseAsync(mouse => ScreenPoints.DragFromHereAsync(mouse, end));
                break;
            case WebActionType.Drag:
                if (endTarget is null)
                {
                    return new WebActionResult(
                        request.SessionId, WebActionStatus.InvalidRequest,
                        page.Url, false, null, "A drag ends at endRef, or at the point toX, toY.");
                }

                await locator.DragToAsync(
                    endTarget.Locator,
                    new() { Timeout = _gestureTimeoutMs });
                break;
            default:
                return new WebActionResult(
                    request.SessionId, WebActionStatus.InvalidRequest,
                    page.Url, false, null,
                    $"{request.Action} is done to the page, not to an element: leave ref out.");
        }

        return null;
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
}