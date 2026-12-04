namespace Infrastructure.Clients.Browser;

// Page functions ModalDismisser splices into its in-page scripts: one copy each, so its steps cannot disagree.
internal static class ModalPageScripts
{
    // An approximation of the accessible name, close enough for a substring match: aria-labelledby (resolved
    // in the element's own tree, so inside a shadow root too), aria-label, visible text, then the attribute
    // names. One function, so the name the judge is shown is the name the word step narrows on.
    internal const string AccessibleNameJs =
        """
        el => {
            const clean = v => String(v).replace(/\s+/g, ' ').trim();
            const byIds = el.getAttribute('aria-labelledby');
            if (byIds) {
                const name = clean(byIds.split(/\s+/)
                    .map(id => el.getRootNode().getElementById(id))
                    .filter(Boolean)
                    .map(ref => ref.textContent || '')
                    .join(' '));
                if (name) return name;
            }
            const label = el.getAttribute('aria-label');
            if (label && label.trim()) return clean(label);
            const text = clean(el.textContent || '');
            if (text) return text;
            for (const c of [el.value, el.getAttribute('title'), el.getAttribute('alt')]) {
                if (c && String(c).trim()) return clean(c);
            }
            return '';
        }
        """;

    // An <a> whose raw href points off the page is no dismissal control, whatever its name says.
    internal const string NavigatesAwayJs =
        """
        (el, currentUrl) => {
            if (el.tagName.toLowerCase() !== 'a') return false;
            const href = el.getAttribute('href');
            if (!href) return false;
            const lower = href.toLowerCase();
            if (lower.startsWith('javascript:') || href.startsWith('#')) return false;
            let absolute = null;
            try { absolute = new URL(href); } catch { absolute = null; }
            if (!absolute) return true;
            const current = new URL(currentUrl);
            return absolute.host !== current.host || absolute.pathname !== current.pathname;
        }
        """;

    // A matched container that is an overlay, not content: fixed or sticky, or absolute and either stacked
    // above the page or covering a serious part of the viewport. The scan and the judge's listing share it,
    // so they agree on which container's buttons are the wall's.
    internal const string OverlayPredicateJs =
        """
        el => {
            const r = el.getBoundingClientRect();
            if (r.width <= 0 || r.height <= 0) return false;
            const s = getComputedStyle(el);
            if (s.visibility === 'hidden' || s.display === 'none' || parseFloat(s.opacity) === 0) return false;
            if (s.position === 'fixed' || s.position === 'sticky') return true;
            if (s.position === 'absolute') {
                const z = parseInt(s.zIndex, 10);
                if (Number.isFinite(z) && z >= 1) return true;
                const viewport = window.innerWidth * window.innerHeight;
                if (viewport > 0 && (r.width * r.height) / viewport >= 0.15) return true;
            }
            return false;
        }
        """;
}