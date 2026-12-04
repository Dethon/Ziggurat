using System.Text.Json;
using Domain.Contracts;
using Domain.Judgments;
using Domain.Tools.Web;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// The third step: an overlay's controls listed for the judge, and its pick clicked by index into that list.
public partial class ModalDismisser
{
    private static async Task<ModalOverlayOutcome> TryJudgeSafeAsync(
        IPage page, ModalPattern pattern, ModalJudge modalJudge, JudgmentCaller caller, CancellationToken ct)
    {
        try
        {
            return await TryJudgeAsync(page, pattern, modalJudge, caller, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return ModalOverlayOutcome.LeftStanding(pattern.Type);
        }
    }

    private static async Task<ModalOverlayOutcome> TryJudgeAsync(
        IPage page, ModalPattern pattern, ModalJudge modalJudge, JudgmentCaller caller, CancellationToken ct)
    {
        var urlBefore = page.Url;
        var containerSelector = pattern.ContainerSelector ?? "*";
        var locator = page.Locator(containerSelector).Locator(ControlSelector);
        var controls = await ListOverlayControlsAsync(locator, containerSelector, urlBefore, modalJudge.MaxControls);
        if (controls.Count == 0)
        {
            return ModalOverlayOutcome.LeftStanding(pattern.Type);
        }

        var pick = await modalJudge.PickAsync(pattern.Type, controls, caller, ct);
        if (pick.Status != ModalPickStatus.Picked)
        {
            return ModalOverlayOutcome.LeftStanding(pattern.Type, pick);
        }

        // The judge took hundreds of milliseconds and the click resolves the list afresh: a different name at
        // that index means the page moved, and the click would land on whatever took the control's place.
        var control = controls.First(c => c.Index == pick.Index);
        var target = locator.Nth(control.Index);
        if ((await AccessibleNamesAsync(target)).FirstOrDefault() != control.Name)
        {
            return ModalOverlayOutcome.LeftStanding(pattern.Type, pick);
        }

        try
        {
            if (!await ClickWithoutLeavingAsync(page, target, urlBefore, ct, JudgedClickTimeoutMs))
            {
                return ModalOverlayOutcome.LeftStanding(pattern.Type, pick);
            }
        }
        catch (PlaywrightException)
        {
            return ModalOverlayOutcome.LeftStanding(pattern.Type, pick);
        }

        return new ModalOverlayOutcome(
            pattern.Type,
            ModalDismissalPath.Judgment,
            new ModalDismissed(pattern.Type, $"judgment({control.Index})", control.Name),
            pick.Confidence,
            pick.Latency);
    }

    // The pick is one control, so it is given time to stop moving: a wall still sliding in, or a busy host,
    // took a click past a second. The cheap steps keep a second each: they try candidates in turn, and one
    // that cannot be clicked must not hold up the browse.
    private const int JudgedClickTimeoutMs = 5000;

    // What a person would click to answer a wall, chained under the container selector.
    internal const string ControlSelector =
        "button, a, input[type='submit'], input[type='button'], [role='button']";

    // In document order, capped. Listed only when visible, inside a container that is itself an overlay (the
    // container selectors also match content, whose buttons are the page's own), and not navigating away,
    // so a judgment never clicks what the cheap steps could not.
    private static async Task<IReadOnlyList<ModalControl>> ListOverlayControlsAsync(
        ILocator controls,
        string containerSelector,
        string urlBefore,
        int maxControls)
    {
        try
        {
            var raw = await controls.EvaluateAllAsync<JsonElement>(
                $$"""
                (els, [containerSelector, currentUrl, maxControls]) => {
                    const nameOf = {{ModalPageScripts.AccessibleNameJs}};
                    const isOverlay = {{ModalPageScripts.OverlayPredicateJs}};
                    const navigatesAway = {{ModalPageScripts.NavigatesAwayJs}};
                    const inOverlay = el => {
                        let c = el;
                        while (c) {
                            c = c.parentElement ?? c.getRootNode()?.host ?? null;
                            if (c && c.matches && c.matches(containerSelector) && isOverlay(c)) return true;
                        }
                        return false;
                    };
                    const listed = [];
                    for (let i = 0; i < els.length && listed.length < maxControls; i++) {
                        const el = els[i];
                        const r = el.getBoundingClientRect();
                        if (r.width <= 0 || r.height <= 0) continue;
                        if (getComputedStyle(el).visibility === 'hidden') continue;
                        if (!inOverlay(el)) continue;
                        if (navigatesAway(el, currentUrl)) continue;
                        const name = nameOf(el);
                        if (!name) continue;
                        listed.push({ index: i, role: el.tagName.toLowerCase() === 'a' ? 'link' : 'button', name });
                    }
                    return listed;
                }
                """,
                new object[] { containerSelector, urlBefore, maxControls });

            return raw.EnumerateArray()
                .Select(entry => new ModalControl(
                    entry.GetProperty("index").GetInt32(),
                    entry.GetProperty("role").GetString() ?? "button",
                    entry.GetProperty("name").GetString() ?? ""))
                .ToList();
        }
        catch (PlaywrightException)
        {
            return [];
        }
    }
}