using System.Text.Json;
using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// Why a gesture that timed out could not land, asked of the page rather than read out of Playwright's log:
// the element is disabled, has no box, or sits under another. "Operation timed out" with a guess about
// overlays sent a model to force a click on a button that was only disabled.
// Its status says whether trying again is worth anything: a cover may be closed or pass, a slow element may be
// ready next time; a disabled or hidden one stays so until the page changes, and one that left is gone.
internal sealed record GestureBlock(string Message, string Hint, WebActionStatus Status = WebActionStatus.Timeout)
{
    private const string ProbeScript = $$"""
        (selector) => {
            {{RefScripts.Deep}}
            // Through shadow roots, both ways: the point's innermost element, and whether one holds the other.
            const at = (x, y) => {
                let top = document.elementFromPoint(x, y);
                while (top && top.shadowRoot) {
                    const inner = top.shadowRoot.elementFromPoint(x, y);
                    if (!inner || inner === top) break;
                    top = inner;
                }
                return top;
            };
            const up = node => node.parentNode || node.host || null;
            const holds = (outer, inner) => {
                for (let node = inner; node; node = up(node)) if (node === outer) return true;
                return false;
            };
            const el = findDeep(selector);
            if (!el) return { reason: 'gone' };
            if (el.disabled || el.getAttribute('aria-disabled') === 'true' || el.closest('fieldset[disabled]')) {
                return { reason: 'disabled' };
            }
            const box = el.getBoundingClientRect();
            const style = getComputedStyle(el);
            if (box.width === 0 || box.height === 0 || style.visibility === 'hidden' || style.display === 'none') {
                return { reason: 'hidden' };
            }
            const top = at(box.left + box.width / 2, box.top + box.height / 2);
            if (!top || holds(el, top) || holds(top, el)) return { reason: 'unknown' };
            // The cover itself, not the leaf of it under the pointer.
            let cover = top;
            while (cover.parentElement && !holds(cover.parentElement, el)) cover = cover.parentElement;
            const classes = typeof cover.className === 'string'
                ? cover.className.trim().split(/\s+/).filter(Boolean).slice(0, 2) : [];
            const refs = [...cover.querySelectorAll('[data-ref]')].map(e => e.getAttribute('data-ref'));
            if (cover.hasAttribute('data-ref')) refs.unshift(cover.getAttribute('data-ref'));
            return {
                reason: 'covered',
                cover: cover.tagName.toLowerCase() + (cover.id ? '#' + cover.id : '') + classes.map(c => '.' + c).join(''),
                text: (cover.innerText || '').replace(/\s+/g, ' ').trim().substring(0, 80),
                refs: refs.slice(0, 8)
            };
        }
        """;

    private const string ForceAdvice =
        "Retry once with force only if the cover is a decoration with nothing on it to press.";

    public static async Task<GestureBlock> DescribeAsync(AccessibilitySnapshotService.RefTarget target, string @ref)
    {
        JsonElement probe;
        try
        {
            probe = await target.Frame.EvaluateAsync<JsonElement>(ProbeScript, target.Selector);
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            return Unknown(@ref);
        }

        return probe.GetProperty("reason").GetString() switch
        {
            "gone" => new GestureBlock(
                $"Element {@ref} left the page while it was being acted on.",
                "Call web_snapshot to see the page as it is now.",
                WebActionStatus.ElementNotFound),
            "disabled" => new GestureBlock(
                $"Element {@ref} is disabled, so the page does not let it be used yet.",
                "Look at what the page still wants first (a required field, a box to tick); call web_snapshot "
                + "to see its state.",
                WebActionStatus.NotActionable),
            "hidden" => new GestureBlock(
                $"Element {@ref} is not shown on the page any more.",
                "Call web_snapshot to see what replaced it; it may sit behind a menu or tab that has to be opened.",
                WebActionStatus.NotActionable),
            "covered" => Covered(@ref, probe),
            _ => Unknown(@ref)
        };
    }

    private static GestureBlock Covered(string @ref, JsonElement probe)
    {
        var cover = probe.GetProperty("cover").GetString();
        var text = probe.GetProperty("text").GetString();
        var refs = probe.GetProperty("refs").EnumerateArray().Select(r => r.GetString()).OfType<string>().ToList();
        var said = string.IsNullOrEmpty(text) ? "" : $" (\"{text}\")";
        return new GestureBlock(
            $"Element {@ref} is covered by <{cover}>{said}, which took the click's place.",
            refs.Count > 0
                ? $"The cover holds {string.Join(", ", refs)}: act on the one that closes or answers it, then "
                  + $"repeat this action. {ForceAdvice}"
                : $"Call web_snapshot to see the cover and close it first. {ForceAdvice}");
    }

    private static GestureBlock Unknown(string @ref) => new(
        $"Element {@ref} did not become ready to act on in time.",
        "Call web_snapshot to see the page as it is now, then act again.");
}