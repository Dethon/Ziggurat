using System.Text.Json;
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
            // Only the ref-less back falls to the tab last touched.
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
                    superseded.CurrentUrl, false, null, null, RefUrl: superseded.Url),
                TabOutcome<WebActionResult>.Closed closed => new WebActionResult(
                    request.SessionId, WebActionStatus.RefClosed,
                    null, false, null, null, RefUrl: closed.Url),
                TabOutcome<WebActionResult>.Unresponsive hung => new WebActionResult(
                    request.SessionId, WebActionStatus.Error,
                    hung.Url, false, null, UnresponsiveMessage(hung.Url)),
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
                return acted.ShortCircuit;
            },
            answer: ctx => AnswerFromActedTabAsync(request, ctx, before!),
            popup: new PopupAnswer<WebActionResult>(
                StampPolicy.Restamp(RefNamespace.Element),
                ctx => AnswerFromPopupAsync(request.SessionId, ctx)),
            ct);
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
                    "snapshot was taken. Call web_snapshot to get current refs, then retry."), null);
            }

            // preserveRefs: the locator depends on the data-ref attributes a capture would clear.
            var captured = await _snapshotService.CaptureAsync(page, null, request.SessionId, preserveRefs: true);
            var before = new PageBefore(
                CountLines(captured.Snapshot.Split('\n').Select(StripRefs)),
                CountLines(TextLines(await _snapshotService.VisibleTextAsync(page, target.Frame))),
                target.Frame);
            var nearbyBefore = request.Action == WebActionType.Click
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
                    await locator.ClickAsync(new() { Force = request.Force, Timeout = GestureTimeoutMs });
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
                    await locator.PressAsync(request.Value ?? "Enter", new() { Timeout = GestureTimeoutMs });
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
                case WebActionType.Drag:
                    if (string.IsNullOrEmpty(request.EndRef))
                    {
                        return new ElementActOutcome(new WebActionResult(
                            request.SessionId, WebActionStatus.Error,
                            page.Url, false, null, "endRef is required for drag action."), null);
                    }

                    await locator.DragToAsync(
                        (await AccessibilitySnapshotService.FindRefAsync(page, request.EndRef)).Locator,
                        new() { Timeout = GestureTimeoutMs });
                    break;
                default:
                    return new ElementActOutcome(new WebActionResult(
                        request.SessionId, WebActionStatus.Error,
                        page.Url, false, null, $"Unhandled element action: {request.Action}"), null);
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
                request.SessionId, WebActionStatus.Timeout,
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

    private async Task<WebActionResult> AnswerFromActedTabAsync(
        WebActionRequest request, TabWorkContext ctx, PageBefore before)
    {
        var page = ctx.Page;
        // A move within the page (a fragment) is the same page, and its diff says what the move showed.
        var navigationOccurred = ctx.DocumentReplaced is true
                                 || WithoutFragment(page.Url) != WithoutFragment(ctx.UrlBefore);

        var after = await CaptureNumberedAsync(request.SessionId, ctx, null);

        // A diff of a new page would repeat all of it as removed and added.
        var snapshot = navigationOccurred
            ? after
            : BuildSnapshotDiff(
                before, after, TextLines(await _snapshotService.VisibleTextAsync(page, before.ActedIn)),
                request.Ref!, request.Action);

        return new WebActionResult(request.SessionId, WebActionStatus.Success,
            page.Url, navigationOccurred, snapshot, null)
        {
            AsPerson = IsAPersons(ctx),
            Dialogs = ctx.TakeDialogs(),
            PageText = navigationOccurred ? await PageOpeningAsync(page) : null
        };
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
    private static Task MarkDocumentAsync(IPage page) =>
        page.EvaluateAsync($"() => {{ document.{DocumentMark} = true; }}");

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
        var page = ctx.Page;
        await SmartWaitAsync(target, request, ct);
        var asked = await watch.RequestsAnsweredAsync(_gestureRequestGrace, _sessions.Time, ct);

        for (var followed = 0;
             followed < MaxFollowedNavigations && await IsLeavingAsync(page, watch.Navigation);
             followed++)
        {
            await watch.Navigation.WaitAsync(TimeSpan.FromMilliseconds(_navigationTimeoutMs), ct);
            await WaitForReadyStateAsync(page);
        }

        ctx.DocumentReplaced = await IsNewDocumentAsync(page);
        if (ctx.DocumentReplaced is true || page.Url != ctx.UrlBefore)
        {
            await WaitForReadyStateAsync(page);

            // A confirmation the page's own script draws is read once it stops changing.
            await WaitForDomStabilityAsync(page, ct);
            return;
        }

        if (asked)
        {
            // The answer just arrived; what it draws is read once drawn.
            await WaitForDomStabilityAsync(page, ct);
        }

        // A click that opened a popup looks, from its own page, like one that did nothing.
        if (nearbyBefore is not null && await GetNearbyHtmlAsync(target) == nearbyBefore)
        {
            await ctx.WaitForPopupAsync(_popupGrace);
        }
    }

    private static async Task SmartWaitAsync(
        AccessibilitySnapshotService.RefTarget target, WebActionRequest request, CancellationToken ct)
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

        var snapshot = await CaptureNumberedAsync(sessionId, ctx, null);
        ctx.LeftByAction = true;

        return new WebActionResult(sessionId, WebActionStatus.Success,
            ctx.Page.Url, true, snapshot, null)
        {
            AsPerson = IsAPersons(ctx),
            Dialogs = ctx.TakeDialogs(),
            PageText = await PageOpeningAsync(ctx.Page)
        };
    }

    private async Task<WebActionResult> ExecuteBackAsync(WebActionRequest request, TabWorkContext ctx)
    {
        var page = ctx.Page;
        if (request.Action != WebActionType.Back)
        {
            return new WebActionResult(request.SessionId, WebActionStatus.Error,
                page.Url, false, null, $"ref is required for {request.Action} action.");
        }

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