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
            // Only the ref-less back falls to the tab last touched. Each wall maps to its action status here, once.
            var outcome = request.Action == WebActionType.Back || string.IsNullOrEmpty(request.Ref)
                ? await _sessions.OnCurrentTabAsync(
                    request.SessionId, StampPolicy.Restamp(RefNamespace.Element),
                    ctx => ExecuteBackAsync(request, ctx), ct)
                : await ExecuteElementActionAsync(request, ct);

            return outcome switch
            {
                TabOutcome<WebActionResult>.Ran ran => ran.Result,
                TabOutcome<WebActionResult>.Superseded superseded => new WebActionResult(
                    request.SessionId, WebActionStatus.RefSuperseded,
                    superseded.CurrentUrl, false, null, null, null, RefUrl: superseded.Url),
                TabOutcome<WebActionResult>.Closed closed => new WebActionResult(
                    request.SessionId, WebActionStatus.RefClosed,
                    null, false, null, null, null, RefUrl: closed.Url),
                TabOutcome<WebActionResult>.Unresponsive hung => new WebActionResult(
                    request.SessionId, WebActionStatus.Error,
                    hung.Url, false, null, null, UnresponsiveMessage(hung.Url)),
                _ => new WebActionResult(request.SessionId, WebActionStatus.SessionNotFound,
                    null, false, null, null, "Session not found. Use web_browse first.")
            };
        }
        catch (PlaywrightException ex) when (IsConnectionClosed(ex))
        {
            _sessions.Remove(request.SessionId);
            return new WebActionResult(request.SessionId, WebActionStatus.SessionNotFound,
                null, false, null, null, "Session lost (browser disconnected). Call web_browse to start again.");
        }
        catch (TimeoutException)
        {
            return new WebActionResult(request.SessionId, WebActionStatus.Timeout,
                null, false, null, null, "Operation timed out.");
        }
        catch (PlaywrightException ex)
        {
            var status = ex.Message.Contains("not found") || ex.Message.Contains("no element")
                ? WebActionStatus.ElementNotFound
                : WebActionStatus.Error;
            return new WebActionResult(request.SessionId, status,
                null, false, null, null, ex.Message);
        }
        catch (Exception ex)
        {
            return new WebActionResult(request.SessionId, WebActionStatus.Error,
                null, false, null, null, ex.Message);
        }
    }

    private async Task<TabOutcome<WebActionResult>> ExecuteElementActionAsync(
        WebActionRequest request, CancellationToken ct)
    {
        Dictionary<string, int>? beforeLines = null;
        return await _sessions.OnRefAsync(
            request.SessionId, request.Ref!,
            StampPolicy.AugmentUnlessNavigated(RefNamespace.Element),
            act: async ctx =>
            {
                var acted = await ActOnElementAsync(request, ctx, ct);
                beforeLines = acted.BeforeLines;
                return acted.ShortCircuit;
            },
            answer: ctx => AnswerFromActedTabAsync(request, ctx, beforeLines!),
            popup: new PopupAnswer<WebActionResult>(
                StampPolicy.Restamp(RefNamespace.Element),
                ctx => AnswerFromPopupAsync(request.SessionId, ctx)),
            ct);
    }

    // A non-null ShortCircuit is a refusal decided before or during the act; null, the answer phase decides.
    private sealed record ElementActOutcome(
        WebActionResult? ShortCircuit, Dictionary<string, int>? BeforeLines);

    private async Task<ElementActOutcome> ActOnElementAsync(
        WebActionRequest request, TabWorkContext ctx, CancellationToken ct)
    {
        var page = ctx.Page;
        try
        {
            var locator = AccessibilitySnapshotService.ResolveRef(page, request.Ref!);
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
                    page.Url, false, null, null,
                    $"Element {request.Ref} is no longer on the page — the page has changed since the " +
                    "snapshot was taken. Call web_snapshot to get current refs, then retry."), null);
            }

            // preserveRefs: the locator depends on the data-ref attributes a capture would clear.
            var before = await _snapshotService.CaptureAsync(page, null, request.SessionId, preserveRefs: true);
            var beforeLines = SnapshotLinesForDiff(before.Snapshot);
            var targetSelector = $"[data-ref='{request.Ref}']";
            var nearbyBefore = request.Action == WebActionType.Click
                ? await GetNearbyHtmlAsync(page, targetSelector)
                : null;

            // Listening before the gesture (one begun after races the navigation), and for the commit alone: the
            // load event held a posted-and-redirected form's answer the whole thirty seconds when it came late.
            var navigated = request.WaitForNavigation
                ? page.WaitForURLAsync(url => url != ctx.UrlBefore,
                    new() { Timeout = 30000, WaitUntil = WaitUntilState.Commit })
                : null;
            _ = navigated?.ContinueWith(static t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);

            switch (request.Action)
            {
                case WebActionType.Click:
                    await locator.ClickAsync(new() { Force = request.Force });
                    break;
                case WebActionType.Type:
                    await locator.ClearAsync();
                    await locator.PressSequentiallyAsync(request.Value ?? "", new() { Delay = 50 });
                    break;
                case WebActionType.Fill:
                    await locator.FillAsync(request.Value ?? "");
                    break;
                case WebActionType.Select:
                    await locator.SelectOptionAsync(request.Value ?? "");
                    break;
                case WebActionType.Press:
                    await locator.PressAsync(request.Value ?? "Enter");
                    break;
                case WebActionType.Clear:
                    await locator.ClearAsync();
                    break;
                case WebActionType.Hover:
                    await locator.HoverAsync();
                    break;
                case WebActionType.Focus:
                    await locator.FocusAsync();
                    break;
                case WebActionType.Drag:
                    if (string.IsNullOrEmpty(request.EndRef))
                    {
                        return new ElementActOutcome(new WebActionResult(
                            request.SessionId, WebActionStatus.Error,
                            page.Url, false, null, null, "endRef is required for drag action."), null);
                    }

                    await locator.DragToAsync(AccessibilitySnapshotService.ResolveRef(page, request.EndRef));
                    break;
                default:
                    return new ElementActOutcome(new WebActionResult(
                        request.SessionId, WebActionStatus.Error,
                        page.Url, false, null, null, $"Unhandled element action: {request.Action}"), null);
            }

            if (navigated is not null)
            {
                try
                {
                    await navigated;
                }
                catch (TimeoutException)
                {
                    await page.WaitForLoadStateAsync(LoadState.NetworkIdle,
                        new() { Timeout = 15000 });
                }

                // The document's own word, not Playwright's record of its events, which after a click from a
                // page Back returned to sometimes missed a DOMContentLoaded right on the commit.
                try
                {
                    await page.WaitForFunctionAsync("() => document.readyState !== 'loading'", null,
                        new() { Timeout = 15000, PollingInterval = 50 });
                }
                catch (TimeoutException)
                {
                    // A document still parsing after that is read as it stands.
                }

                // As a browse does: a confirmation its own script draws is read once it stops changing.
                await WaitForDomStabilityAsync(page, ct);
            }
            else
            {
                await SmartWaitAsync(page, request, ct);

                // A click that opened a popup looks, from its own page, like one that did nothing.
                if (nearbyBefore is not null
                    && page.Url == ctx.UrlBefore
                    && await GetNearbyHtmlAsync(page, targetSelector) == nearbyBefore)
                {
                    await ctx.WaitForPopupAsync(_popupGrace);
                }
            }

            return new ElementActOutcome(null, beforeLines);
        }
        catch (Exception ex) when (BrowserSessionManager.IsConnectionClosed(ex))
        {
            // The module tells this tab's death apart from the connection's.
            throw;
        }
        catch (TimeoutException)
        {
            return new ElementActOutcome(new WebActionResult(
                request.SessionId, WebActionStatus.Timeout,
                page.Url, false, null, null, "Operation timed out."), null);
        }
        catch (PlaywrightException ex)
        {
            var status = ex.Message.Contains("not found") || ex.Message.Contains("no element")
                ? WebActionStatus.ElementNotFound
                : WebActionStatus.Error;
            return new ElementActOutcome(new WebActionResult(
                request.SessionId, status,
                page.Url, false, null, null, ex.Message), null);
        }
    }

    private async Task<WebActionResult> AnswerFromActedTabAsync(
        WebActionRequest request, TabWorkContext ctx, Dictionary<string, int> beforeLines)
    {
        var page = ctx.Page;
        var navigationOccurred = page.Url != ctx.UrlBefore;

        // Same document: only elements the action surfaced get fresh numbers (ctx.AugmentRefs); a navigation
        // restamps the new document.
        var after = await CaptureNumberedAsync(request.SessionId, ctx, null);

        // A diff of a new page would repeat all of it as removed and added.
        var snapshot = navigationOccurred
            ? after
            : BuildSnapshotDiff(beforeLines, after, request.Ref!, request.Action);

        return new WebActionResult(request.SessionId, WebActionStatus.Success,
            page.Url, navigationOccurred, snapshot, null, null);
    }

    private async Task SmartWaitAsync(IPage page, WebActionRequest request, CancellationToken ct)
    {
        var (maxWaitMs, intervalMs) = request.Action switch
        {
            WebActionType.Type => (2000, 200),
            WebActionType.Click => (2000, 200),
            WebActionType.Focus => (2000, 200),
            WebActionType.Hover => (1000, 200),
            _ => (300, 300)
        };

        if (request.Ref is null || maxWaitMs <= intervalMs)
        {
            await Task.Delay(maxWaitMs, ct);
            return;
        }

        var targetSelector = $"[data-ref='{request.Ref}']";
        var previousHtml = await GetNearbyHtmlAsync(page, targetSelector);
        var elapsed = 0;
        while (elapsed < maxWaitMs)
        {
            await Task.Delay(intervalMs, ct);
            elapsed += intervalMs;
            var currentHtml = await GetNearbyHtmlAsync(page, targetSelector);
            if (currentHtml == previousHtml)
            {
                break;
            }

            previousHtml = currentHtml;
        }
    }

    private static async Task<string> GetNearbyHtmlAsync(IPage page, string targetSelector)
    {
        return await page.EvaluateAsync<string>("""
            (selector) => {
                const el = document.querySelector(selector);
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
        """, targetSelector);
    }

    // A click that opened a new tab answers from where the site took the model: the popup's URL, content and
    // fresh refs.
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

        var snapshot = await CaptureNumberedAsync(sessionId, ctx, null);

        return new WebActionResult(sessionId, WebActionStatus.Success,
            ctx.Page.Url, true, snapshot, null, null);
    }

    private async Task<WebActionResult> ExecuteBackAsync(WebActionRequest request, TabWorkContext ctx)
    {
        var page = ctx.Page;
        if (request.Action != WebActionType.Back)
        {
            return new WebActionResult(request.SessionId, WebActionStatus.Error,
                page.Url, false, null, null, $"ref is required for {request.Action} action.");
        }

        await page.GoBackAsync(new() { WaitUntil = WaitUntilState.DOMContentLoaded });

        // A back with no history leaves the URL unmoved, so the tab's other refs stay; the restamp still
        // renumbers the elements.
        var snapshot = await CaptureNumberedAsync(request.SessionId, ctx, null);

        return new WebActionResult(request.SessionId, WebActionStatus.Success,
            page.Url, page.Url != ctx.UrlBefore, snapshot, null, null);
    }
}