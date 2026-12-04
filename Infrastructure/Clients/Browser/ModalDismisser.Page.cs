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
        IPage page, ILocator control, string urlBefore, CancellationToken ct, int timeoutMs = 1000)
    {
        try
        {
            await control.ClickAsync(new LocatorClickOptions { Timeout = timeoutMs });
        }
        catch (TimeoutException)
        {
            if (await IsCurrentlyVisibleAsync(control))
            {
                throw;
            }
        }

        await Task.Delay(100, ct);
        if (page.Url != urlBefore && !IsSamePageNavigation(urlBefore, page.Url))
        {
            await page.GoBackAsync(new PageGoBackOptions { Timeout = 5000 });
            return false;
        }

        return true;
    }

    // The accessible name a role locator matched on, not textContent: that is empty for exactly the controls
    // the word step exists to reach (an <input type="submit"> named by its value, an icon button by aria-label).
    private static async Task<IReadOnlyList<string>> AccessibleNamesAsync(ILocator locator)
    {
        try
        {
            return await locator.EvaluateAllAsync<string[]>($$"""els => els.map({{ModalPageScripts.AccessibleNameJs}})""");
        }
        catch
        {
            return [];
        }
    }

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
        IPage page,
        IReadOnlyList<string> buttonSelectors,
        string urlBefore)
    {
        try
        {
            var raw = await page.EvaluateAsync<JsonElement>(
                """
                ([selectors, currentUrl]) => {
                    // querySelectorAll does not cross a shadow boundary, but the page.Locator calls
                    // this replaced did. A CMP rendered as a web component was invisible to the scan,
                    // and because a pattern that fails the gate is dropped entirely, the text
                    // fallback that WOULD have pierced never ran either. Roots are collected once per
                    // call rather than per selector, so the extra '*' traversal is paid once.
                    const roots = [document];
                    (function collect(root) {
                        root.querySelectorAll('*').forEach(e => {
                            if (e.shadowRoot) { roots.push(e.shadowRoot); collect(e.shadowRoot); }
                        });
                    })(document);
                    const queryAllDeep = sel => roots.flatMap(r => Array.from(r.querySelectorAll(sel)));

                    return selectors.map(selector => {
                    let el;
                    try { el = queryAllDeep(selector)[0]; }
                    catch { return { outcome: 2, text: null }; }
                    if (!el) return { outcome: 0, text: null };

                    const r = el.getBoundingClientRect();
                    if (r.width <= 0 || r.height <= 0) return { outcome: 0, text: null };
                    if (getComputedStyle(el).visibility === 'hidden') return { outcome: 0, text: null };

                    if (el.tagName.toLowerCase() === 'a') {
                        const href = el.getAttribute('href');
                        if (href) {
                            const lower = href.toLowerCase();
                            if (!lower.startsWith('javascript:') && !href.startsWith('#')) {
                                let absolute = null;
                                try { absolute = new URL(href); } catch { absolute = null; }
                                if (absolute) {
                                    const current = new URL(currentUrl);
                                    if (absolute.host !== current.host ||
                                        absolute.pathname !== current.pathname) {
                                        return { outcome: 0, text: null };
                                    }
                                } else {
                                    return { outcome: 0, text: null };
                                }
                            }
                        }
                    }

                    return { outcome: 1, text: el.textContent };
                    });
                }
                """,
                new object[] { buttonSelectors.ToArray(), urlBefore });

            return raw.EnumerateArray()
                .Select(entry => new ButtonProbe(
                    (ButtonProbeOutcome)entry.GetProperty("outcome").GetInt32(),
                    entry.GetProperty("text").ValueKind == JsonValueKind.Null
                        ? null
                        : entry.GetProperty("text").GetString()))
                .ToList();
        }
        catch
        {
            // An unevaluable page sends every selector the Playwright way, rather than finding nothing to dismiss.
            return buttonSelectors
                .Select(_ => new ButtonProbe(ButtonProbeOutcome.Unsupported, null))
                .ToList();
        }
    }

    // Per pattern, in one round trip: whether the page shows a real overlay, not content that matched a generic
    // container selector ([class*='age']). Per-candidate Playwright calls cost seconds a poll.
    private static async Task<IReadOnlyList<bool>> DetectOverlayContainersAsync(
        IPage page,
        IReadOnlyList<ModalPattern> patterns)
    {
        var selectors = patterns.Select(p => p.ContainerSelector ?? string.Empty).ToArray();

        try
        {
            return await page.EvaluateAsync<bool[]>(
                $$"""
                ([selectors, maxScanned]) => {
                    const isOverlay = {{ModalPageScripts.OverlayPredicateJs}};
                    // querySelectorAll does not cross a shadow boundary, but the page.Locator calls
                    // this replaced did. A CMP rendered as a web component was invisible to the scan,
                    // and because a pattern that fails the gate is dropped entirely, the text
                    // fallback that WOULD have pierced never ran either. Roots are collected once per
                    // call rather than per selector, so the extra '*' traversal is paid once.
                    const roots = [document];
                    (function collect(root) {
                        root.querySelectorAll('*').forEach(e => {
                            if (e.shadowRoot) { roots.push(e.shadowRoot); collect(e.shadowRoot); }
                        });
                    })(document);
                    const queryAllDeep = sel => roots.flatMap(r => Array.from(r.querySelectorAll(sel)));

                    return selectors.map(selector => {
                    if (!selector) return true;
                    let elements;
                    try { elements = queryAllDeep(selector); }
                    catch { return false; }
                    const limit = Math.min(elements.length, maxScanned);
                    // 'absolute' alone is not an overlay (see OverlayPredicateJs). Dropping the old
                    // 10-container cap was right — a real banner can sit behind more than ten
                    // same-class elements — but it also exposed every incidental absolutely
                    // positioned box on the page, and one of those opening a pattern hands the
                    // loose text fallbacks a licence to click. AgeGate's list contains "si", which
                    // substring-matches a site's own "Sign in". A real absolute overlay declares
                    // itself: it stacks above the content, or it covers a serious part of the
                    // viewport.
                    for (let i = 0; i < limit; i++) {
                        if (isOverlay(elements[i])) return true;
                    }
                    return false;
                    });
                }
                """,
                new object[] { selectors, MaxContainersScanned });
        }
        catch
        {
            // A page that cannot be evaluated (navigating, closed) has no overlay this pass.
            return selectors.Select(_ => false).ToArray();
        }
    }

    // The present state, without polling as WaitForAsync does; false for a locator matching nothing.
    private static async Task<bool> IsCurrentlyVisibleAsync(ILocator locator)
    {
        try
        {
            return await locator.IsVisibleAsync();
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> WouldCauseNavigationAsync(ILocator element, string currentUrl)
    {
        try
        {
            var tagName = await element.EvaluateAsync<string>("el => el.tagName.toLowerCase()");

            if (tagName == "a")
            {
                var href = await element.GetAttributeAsync("href");
                if (!string.IsNullOrEmpty(href))
                {
                    if (href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
                        href == "#" ||
                        href.StartsWith("#"))
                    {
                        return false;
                    }

                    if (Uri.TryCreate(href, UriKind.Absolute, out var absoluteUri))
                    {
                        var currentUri = new Uri(currentUrl);
                        if (absoluteUri.Host != currentUri.Host ||
                            absoluteUri.AbsolutePath != currentUri.AbsolutePath)
                        {
                            return true;
                        }
                    }
                    else if (!href.StartsWith("#"))
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        catch
        {
            // If we can't determine, assume it's safe
            return false;
        }
    }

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