using System.Text.Json;
using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// What the page shows, read in as few round trips as possible, and the click every step makes.
public partial class ModalDismisser
{
    // A control that navigated away was no dismissal: the browser goes back. On a busy machine a click can land
    // and still time out: a control gone after the timeout was clicked, one still there refused.
    private static async Task<bool> ClickWithoutLeavingAsync(
        BoundedPage page, ILocator control, string urlBefore, CancellationToken ct, int timeoutMs = 1000)
    {
        try
        {
            await control.ClickAsync(new LocatorClickOptions { Timeout = timeoutMs });
        }
        catch (TimeoutException)
        {
            if (await IsCurrentlyVisibleAsync(page, control))
            {
                throw;
            }
        }

        await Task.Delay(100, ct);
        if (page.Url != urlBefore && !IsSamePageNavigation(urlBefore, page.Url))
        {
            await page.Playwright.GoBackAsync(new PageGoBackOptions { Timeout = 5000 });
            return false;
        }

        return true;
    }

    // The accessible name a role locator matched on, not textContent: that is empty for exactly the controls
    // the word step exists to reach (an <input type="submit"> named by its value, an icon button by aria-label).
    private static Task<string[]> AccessibleNamesAsync(BoundedPage page, ILocator locator) =>
        page.Main.EvaluateAllAsync<string[]>(locator, $$"""els => els.map({{ModalPageScripts.AccessibleNameJs}})""")
            .IfBetweenDocumentsAsync([]);

    // Stops a selector matching tens of thousands of nodes from stalling the scan; real walls sit far earlier.
    private const int MaxContainersScanned = 5000;

    private enum ButtonProbeOutcome
    {
        NotActionable,
        Actionable,

        // A Playwright-only selector engine (:has()) querySelector cannot parse: decided through Playwright.
        Unsupported
    }

    private readonly record struct ButtonProbe(ButtonProbeOutcome Outcome, string? Text);

    // Per selector, in one round trip. Mirrors Playwright's visibility and WouldCauseNavigationAsync.
    private static async Task<IReadOnlyList<ButtonProbe>> ProbeButtonsAsync(
        BoundedPage page,
        IReadOnlyList<string> buttonSelectors,
        string urlBefore)
    {
        var raw = await page.EvaluateAsync<JsonElement?>(
            $$"""
            ([selectors, currentUrl]) => {
                {{RefScripts.Deep}}
                const navigatesAway = {{ModalPageScripts.NavigatesAwayJs}};
                // A consent wall can be a web component; walked once for all the selectors.
                const roots = deepRoots();

                return selectors.map(selector => {
                let el;
                try { el = allDeep(selector, roots)[0]; }
                catch { return { outcome: 2, text: null }; }
                if (!el) return { outcome: 0, text: null };

                const r = el.getBoundingClientRect();
                if (r.width <= 0 || r.height <= 0) return { outcome: 0, text: null };
                if (getComputedStyle(el).visibility === 'hidden') return { outcome: 0, text: null };

                if (navigatesAway(el, currentUrl)) return { outcome: 0, text: null };
                return { outcome: 1, text: el.textContent };
                });
            }
            """,
            new object[] { buttonSelectors.ToArray(), urlBefore }).IfBetweenDocumentsAsync(null);

        // A page that would not say sends every selector the Playwright way, rather than finding nothing to dismiss.
        return raw is { } probed
            ? probed.EnumerateArray()
                .Select(entry => new ButtonProbe(
                    (ButtonProbeOutcome)entry.GetProperty("outcome").GetInt32(),
                    entry.GetProperty("text").GetString()))
                .ToList()
            : buttonSelectors.Select(_ => new ButtonProbe(ButtonProbeOutcome.Unsupported, null)).ToList();
    }

    // Per pattern, in one round trip: whether the page shows a real overlay, not content that matched a generic
    // container selector ([class*='age']). Per-candidate Playwright calls cost seconds a poll.
    private static async Task<IReadOnlyList<bool>> DetectOverlayContainersAsync(
        BoundedPage page,
        IReadOnlyList<ModalPattern> patterns)
    {
        var selectors = patterns.Select(p => p.ContainerSelector ?? string.Empty).ToArray();

        // A page between two documents has no overlay this pass.
        return await page.EvaluateAsync<bool[]>(
            $$"""
            ([selectors, maxScanned]) => {
                const isOverlay = {{ModalPageScripts.OverlayPredicateJs}};
                {{RefScripts.Deep}}
                // Shadow roots: as in ProbeButtonsAsync.
                const roots = deepRoots();

                return selectors.map(selector => {
                if (!selector) return true;
                let elements;
                try { elements = allDeep(selector, roots); }
                catch { return false; }
                const limit = Math.min(elements.length, maxScanned);
                // No small cap: a real banner can sit behind many same-class elements. That is why a
                // bare 'absolute' box is no overlay (OverlayPredicateJs): one opening a pattern lets the
                // loose text fallbacks click, and AgeGate's "si" matches a site's own "Sign in".
                for (let i = 0; i < limit; i++) {
                    if (isOverlay(elements[i])) return true;
                }
                return false;
                });
            }
            """,
            new object[] { selectors, MaxContainersScanned }).IfBetweenDocumentsAsync(new bool[selectors.Length]);
    }

    // The present state, without polling as WaitForAsync does; false for a locator matching nothing.
    private static Task<bool> IsCurrentlyVisibleAsync(BoundedPage page, ILocator locator) =>
        page.Main.IsVisibleAsync(locator).IfBetweenDocumentsAsync(false);

    // A link that is gone, or cannot be asked, is taken for safe.
    private static Task<bool> WouldCauseNavigationAsync(BoundedPage page, ILocator element, string currentUrl) =>
        page.Main.EvaluateAllAsync<bool>(
                element, $"([el], currentUrl) => !!el && ({ModalPageScripts.NavigatesAwayJs})(el, currentUrl)", currentUrl)
            .IfBetweenDocumentsAsync(false);

    private static bool IsSamePageNavigation(string urlBefore, string urlAfter)
    {
        // Only the fragment changed.
        if (Uri.TryCreate(urlBefore, UriKind.Absolute, out var uriBefore) &&
            Uri.TryCreate(urlAfter, UriKind.Absolute, out var uriAfter))
        {
            return uriBefore.GetLeftPart(UriPartial.Query) == uriAfter.GetLeftPart(UriPartial.Query);
        }

        return false;
    }
}