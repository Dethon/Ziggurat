namespace Infrastructure.Clients.Browser;

// Whether a person sees what a page holds, asked from the page's root inwards: how an element is shown is what is around
// it and its own styles. One answer for whoever reads a page, its words (PageCopy) and its controls
// (AccessibilitySnapshotScripts). Whether a gesture can land is Playwright's to say, whose visible is any box with a size.
internal static class PageShown
{
    // A look is how an element is shown: hidden, what its own words are; gone, whether nothing in it can be shown
    // again; fold, whether it is in a box shut by its size, and as foldOf says.
    // lookOf(el, style, around): its look, in what looks as around does. IN_SIGHT is around the root, and OUT_OF_SIGHT
    // around whatever its parent does not show, which shutAway(el, style) tells of each child.
    // lookAround(el): the look of what is around it. shownIn(el): what it is drawn in, up from a slot too.
    // Needs RefScripts.Deep.
    public const string Script = """
        // A page not shown at all says nothing of its parts by it.
        const shownRoot = document.body || document.documentElement;
        const shownAs = shownRoot ? getComputedStyle(shownRoot).visibility : '';
        const IN_SIGHT = { hidden: false, gone: false, fold: null };
        const OUT_OF_SIGHT = { hidden: true, gone: true, fold: null };
        // What is in them stands for them where they cannot be shown.
        const REPLACED = new Set(['canvas', 'video', 'audio']);
        // A box to tick is see-through, or of no size, where the page draws its own in its place: a person uses it by that.
        const DRAWN_FOR = new Set(['input', 'select', 'textarea']);

        const isOutOfFlow = style => style.position === 'absolute' || style.position === 'fixed';
        const isBox = style => style.display !== 'inline' && style.display !== 'contents';
        const hasNoSize = el => {
            const box = el.getBoundingClientRect();
            return box.width === 0 || box.height === 0;
        };
        // Cut to nothing: at the sides that have no size, and not at the others alone.
        const isCutAway = (el, style) => {
            if (DRAWN_FOR.has(el.localName) || (style.overflowX === 'visible' && style.overflowY === 'visible')) return false;
            const box = el.getBoundingClientRect();
            return (box.width === 0 && style.overflowX !== 'visible') || (box.height === 0 && style.overflowY !== 'visible');
        };
        // Whatever is in it. See-through and in its place, it is a part that fades in as it is scrolled to; text
        // cut to a pixel is told to whoever has the page read to them, and is as shown as the rest.
        const isGone = (el, style) => style.display === 'none'
            || (!DRAWN_FOR.has(el.localName) && ((style.opacity === '0' && isOutOfFlow(style))
                || ((style.transform !== 'none' || style.scale !== 'none') && isBox(style) && hasNoSize(el)
                    && el.offsetWidth > 0 && el.offsetHeight > 0)));

        // Shut by its size rather than by its display, as an accordion is: it holds back what is laid out in it,
        // and not what is placed around it ('loose'), or on the screen itself.
        const foldOf = (el, style, around) => {
            const holdsPlaced = style.position !== 'static';
            const fold = style.position === 'fixed' || (style.position === 'absolute' && around.fold === 'loose')
                ? null : around.fold;
            if (isBox(style) && isCutAway(el, style)) return holdsPlaced ? 'tight' : fold ?? 'loose';
            return fold && holdsPlaced ? 'tight' : fold;
        };

        const lookOf = (el, style, around) => {
            if (el === shownRoot) return IN_SIGHT;
            const gone = around.gone || isGone(el, style), fold = foldOf(el, style, around);
            const hidden = gone || fold !== null
                || (style.visibility !== shownAs && style.visibility !== 'visible' && style.visibility !== '');
            return { hidden, gone, fold };
        };

        const shutAway = (el, style) => {
            if (REPLACED.has(el.localName) || style.contentVisibility === 'hidden') return () => true;
            if (el.localName !== 'details' || el.open) return () => false;
            const summary = [...el.children].find(child => child.localName === 'summary');
            return child => child !== summary;
        };

        const shownIn = el => el.assignedSlot ?? aboveOf(el);

        const lookAround = el => {
            const way = [el];
            for (let up = shownIn(el); up && way.at(-1) !== shownRoot; up = shownIn(up)) way.push(up);
            let look = IN_SIGHT;
            for (let at = way.length - 1; at > 0; at--) {
                const holder = way[at], held = way[at - 1], style = getComputedStyle(holder);
                // A component draws none of its own children that no slot of it places.
                const isLeftOut = holder.shadowRoot && held.parentNode === holder;
                look = isLeftOut || shutAway(holder, style)(held) ? OUT_OF_SIGHT : lookOf(holder, style, look);
            }
            return look;
        };
        """;
}