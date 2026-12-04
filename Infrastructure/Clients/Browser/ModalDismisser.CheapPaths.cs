using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// The two cheap steps: a pattern's button selectors, then the words its controls may be named by.
public partial class ModalDismisser
{
    private async Task<ModalOverlayOutcome?> TryDismissPatternSafeAsync(
        IPage page,
        ModalPattern pattern,
        CancellationToken ct)
    {
        try
        {
            return await TryDismissPatternAsync(page, pattern, ct);
        }
        catch (Exception ex)
        {
            Passed(pattern, "the pass", $"threw {Said(ex)}");
            return null;
        }
    }

    private async Task<ModalOverlayOutcome?> TryDismissPatternAsync(
        IPage page,
        ModalPattern pattern,
        CancellationToken ct)
    {
        var urlBefore = page.Url;

        // One round trip for every selector: Playwright calls per selector re-resolve it each time, ~30 round
        // trips and document traversals a pattern, which cost seconds on large pages.
        var probes = await ProbeButtonsAsync(page, pattern.ButtonSelectors, urlBefore);

        for (var index = 0; index < pattern.ButtonSelectors.Count; index++)
        {
            ct.ThrowIfCancellationRequested();

            var buttonSelector = pattern.ButtonSelectors[index];
            var probe = probes[index];
            if (probe.Outcome == ButtonProbeOutcome.NotActionable)
            {
                continue;
            }

            Passed(pattern, buttonSelector, $"probed {probe.Outcome}");

            try
            {
                var button = page.Locator(buttonSelector).First;

                if (probe.Outcome == ButtonProbeOutcome.Unsupported)
                {
                    if (!await IsCurrentlyVisibleAsync(button) ||
                        await WouldCauseNavigationAsync(button, urlBefore))
                    {
                        Passed(pattern, buttonSelector, "not visible, or would navigate");
                        continue;
                    }
                }

                var buttonText = probe.Outcome == ButtonProbeOutcome.Actionable
                    ? probe.Text
                    : await button.TextContentAsync(new LocatorTextContentOptions { Timeout = 500 });
                if (!await ClickWithoutLeavingAsync(page, button, urlBefore, ct))
                {
                    Passed(pattern, buttonSelector, "clicked, and the page left");
                    continue;
                }

                return new ModalOverlayOutcome(
                    pattern.Type,
                    ModalDismissalPath.Selector,
                    new ModalDismissed(pattern.Type, buttonSelector, buttonText?.Trim()));
            }
            catch (Exception ex)
            {
                Passed(pattern, buttonSelector, $"threw {Said(ex)}");
            }
        }

        // One combined regex per role, not a GetByRole per word: each resolution computes the accessibility
        // tree (250-480 ms on a 1.8 MB page; 18 of them were 4.5-4.9 s of every imdb.com browse). Playwright
        // still matches the accessible name itself. Priority is word-major, role-minor.
        if (pattern.ButtonTextPatterns is { Count: > 0 })
        {
            var nameRegex = TextPatternRegexFor(pattern);

            // Each role resolves on first use: a wall closed by a <button> never pays for the link role.
            var resolved = new List<(ILocator Locator, IReadOnlyList<string> Texts)>();

            async Task<IReadOnlyList<(ILocator Locator, IReadOnlyList<string> Texts)>> roleCandidatesAsync(int upTo)
            {
                while (resolved.Count <= upTo && resolved.Count < _textPatternRoles.Length)
                {
                    var locator = page.GetByRole(
                        _textPatternRoles[resolved.Count], new PageGetByRoleOptions { NameRegex = nameRegex });
                    try
                    {
                        resolved.Add((locator, await AccessibleNamesAsync(locator)));
                    }
                    catch
                    {
                        // A role that cannot be resolved contributes no candidates.
                        resolved.Add((locator, []));
                    }
                }

                return resolved;
            }

            foreach (var textPattern in pattern.ButtonTextPatterns)
            {
                ct.ThrowIfCancellationRequested();

                for (var roleIndex = 0; roleIndex < _textPatternRoles.Length; roleIndex++)
                {
                    var (locator, texts) = (await roleCandidatesAsync(roleIndex))[roleIndex];
                    var index = IndexOfTextMatch(texts, textPattern);
                    if (index < 0)
                    {
                        continue;
                    }

                    var named = $"text({textPattern}) as {_textPatternRoles[roleIndex]} {index} of [{string.Join(", ", texts)}]";

                    try
                    {
                        var candidate = locator.Nth(index);
                        if (!await IsCurrentlyVisibleAsync(candidate) ||
                            await WouldCauseNavigationAsync(candidate, urlBefore))
                        {
                            Passed(pattern, named, "not visible, or would navigate");
                            continue;
                        }

                        if (!await ClickWithoutLeavingAsync(page, candidate, urlBefore, ct))
                        {
                            Passed(pattern, named, "clicked, and the page left");
                            continue;
                        }

                        return new ModalOverlayOutcome(
                            pattern.Type,
                            ModalDismissalPath.Text,
                            new ModalDismissed(pattern.Type, $"text({textPattern})", textPattern));
                    }
                    catch (Exception ex)
                    {
                        Passed(pattern, named, $"threw {Said(ex)}");
                    }
                }
            }
        }

        return null;
    }
}