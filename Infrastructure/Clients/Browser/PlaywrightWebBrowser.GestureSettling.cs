using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// What a gesture sets going, waited out before its answer is read.
public partial class PlaywrightWebBrowser
{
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
}