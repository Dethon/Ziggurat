using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// web_action on the element a ref names: found, checked that it is still the one named, and gestured at.
public partial class PlaywrightWebBrowser
{
    // How long a gesture waits for its element to be ready (shown, enabled, still, uncovered). A cover that
    // has not lifted by then is not a page still loading, and what blocks it is said rather than waited on:
    // the context's 15 s was all dead wait before "Operation timed out."
    internal const float GestureTimeoutMs = 5_000;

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
            if (await GestureAsync(request, page, watch, target, endTarget) is { } refusal)
            {
                return new ElementActOutcome(refusal, null);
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

    // Does what the action names to its element, and answers a refusal where it can be done to none.
    private async Task<WebActionResult?> GestureAsync(
        WebActionRequest request, IPage page, GestureWatch watch,
        AccessibilitySnapshotService.RefTarget target, AccessibilitySnapshotService.RefTarget? endTarget)
    {
        var locator = target.Locator;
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
                if (GestureValues.HoldMs(request.Value) is not { } heldMs)
                {
                    return GestureValues.NotAHold(request, page);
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
                catch (PlaywrightException ex) when (GestureValues.IsNotAKey(ex))
                {
                    return GestureValues.NotAKey(request, page);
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

                if (PageScroll.WheelTurn(request.Value) is not { } turn)
                {
                    return new WebActionResult(
                        request.SessionId, WebActionStatus.InvalidRequest, page.Url, false, null,
                        $"'{request.Value}' is not a way to scroll an element: with a ref, scroll takes down or up "
                        + "(the pane the element is in), or no value to bring it into view. An end is the page's.");
                }

                // The wheel turns whatever scrolls under the pointer, which is the pane the element is in.
                await locator.HoverAsync(new() { Timeout = GestureTimeoutMs });
                await page.Mouse.WheelAsync(0, turn * PageScroll.PaneWheelPx);
                break;
            case WebActionType.Upload:
                if (await PageUploads.GiveAsync(request, page, target, _sessions.Files.AreaOf(request.SessionId)) is { } refusal)
                {
                    return refusal;
                }

                break;
            case WebActionType.Drag when request.EndPoint is { } end:
                if (!ScreenPoints.IsOnScreen(page, end))
                {
                    return ScreenPoints.OffTheScreen(request, page, end);
                }

                if (!await ScreenPoints.IsShownOnScreenAsync(page, locator))
                {
                    return new WebActionResult(
                        request.SessionId, WebActionStatus.InvalidRequest, page.Url, false, null,
                        $"{request.Ref} is not on the screen the point is of, and bringing it there would move the "
                        + "point: scroll to it, then take a screenshot and read the point off that.");
                }

                await locator.HoverAsync(new() { Timeout = GestureTimeoutMs });
                await ScreenPoints.DragFromHereAsync(page, end);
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
                    new() { Timeout = GestureTimeoutMs });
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