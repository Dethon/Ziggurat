using Infrastructure.HtmlProcessing;

namespace Infrastructure.Clients.Browser;

// The page's document as markup to be read, with what only the live page knows written in: what its styles set apart
// and hide (PageMarks), what its components draw in open shadow roots, in its place, which frames a person can see,
// and what a selector names. All of it on a copy: a mark on the page itself is one its own scripts are told of.
internal static class PageCopy
{
    public static Task<string> OfAsync(BoundedPage page, string? selector = null) => page.ReadAsync(Script, selector);

    private const string Script = $$"""
        selector => {
            {{RefScripts.Deep}}
            {{PageShown.Script}}
            if (!document.documentElement) return '';
            const HTML = 'http://www.w3.org/1999/xhtml';
            const APART = '{{PageMarks.Apart}}', HIDDEN = '{{PageMarks.Hidden}}', FRAME = '{{PageMarks.Frame}}';
            const NAMED = '{{PageMarks.Named}}', MARKS = [APART, HIDDEN, FRAME, NAMED];
            // No text of the page's.
            const CODE = new Set(['script', 'style', 'noscript', 'template']);

            let named = new Set();
            if (selector) {
                try { named = new Set(allDeep(selector)); } catch { /* none the browser knows, which its reader says */ }
            }

            // A document no script runs in and nothing is loaded for.
            const paper = document.implementation.createHTMLDocument('');
            // Ours to write: the page's own say nothing.
            const marked = (el, copy) => {
                MARKS.forEach(mark => copy.removeAttribute(mark));
                if (named.has(el)) copy.setAttribute(NAMED, '');
                return copy;
            };
            // Read as it is written, whatever its styles do with it.
            const whole = el => {
                const copy = marked(el, paper.importNode(el, true));
                const within = el.querySelectorAll('*');
                copy.querySelectorAll('*').forEach((part, i) => marked(within[i], part));
                // Where scripts run it holds one text, which would be written out as words of the page.
                copy.querySelectorAll('noscript').forEach(el => el.remove());
                return copy;
            };

            // How it lays out its children: in a row, or one under the other. Null where that is theirs to say.
            const layoutOf = (style, around) => {
                if (style.display === 'contents') return around.layout;
                if (/flex$/.test(style.display)) return style.flexDirection.startsWith('column') ? 'stack' : 'row';
                if (/grid$/.test(style.display)) return style.gridTemplateColumns.split(' ').length > 1 ? 'row' : 'stack';
                return null;
            };

            const apart = (el, style, around) => {
                if (el.namespaceURI !== HTML) return null;
                // Not beside anything itself, it parts what is on either side by its own words alone.
                if (style.display === 'none' || isOutOfFlow(style)) return el.textContent.trim() ? '{{PageMarks.Space}}' : null;
                if (around.layout === 'row') return '{{PageMarks.Space}}';
                if (style.float !== 'none') {
                    // A paragraph's first letter, drawn large.
                    return /^\s*\p{L}\s*$/u.test(el.textContent) ? null : '{{PageMarks.Space}}';
                }
                if (around.layout === null && /^(inline|contents|ruby|$)/.test(style.display)) {
                    // As wide as a space, or wider.
                    const isWide = margin => parseFloat(margin) >= parseFloat(style.fontSize) / 4;
                    const before = isWide(style.marginInlineStart), after = isWide(style.marginInlineEnd);
                    return before && after ? '{{PageMarks.Space}}'
                        : before ? '{{PageMarks.SpaceBefore}}' : after ? '{{PageMarks.SpaceAfter}}' : null;
                }
                return around.inLine || style.display === 'table-cell' ? '{{PageMarks.Space}}' : '{{PageMarks.Line}}';
            };

            const nameOfFrame = (frame, style) => {
                const box = frame.getBoundingClientRect();
                if (box.width < 100 || box.height < 50 || style.visibility !== 'visible') return null;
                const name = (frame.getAttribute('title') || frame.getAttribute('aria-label')
                    || frame.getAttribute('name') || '').trim().substring(0, 80);
                let host = '';
                try { host = new URL(frame.src, location.href).hostname; } catch { /* srcdoc, or no address */ }
                return [name && '"' + name + '"', host && 'from ' + host].filter(Boolean).join(' ') || 'unnamed';
            };

            // The white space between two boxes a row or a stack lays out, which is not shown. The texts between them
            // are one box, however many a script wrote them in, and the white space among its words is.
            const blankBetween = nodes => {
                const blank = new Set();
                let run = [];
                const end = () => {
                    if (run.every(text => !text.data.trim())) run.forEach(text => blank.add(text));
                    run = [];
                };
                for (const node of nodes) {
                    if (node.nodeType === Node.TEXT_NODE) run.push(node);
                    else if (node.nodeType !== Node.COMMENT_NODE) end();
                }
                end();
                return blank;
            };

            // What is still to be read, the next last: a script may nest its elements deeper than one may call itself.
            const left = [];
            const readLater = (nodes, into, aroundEach) => {
                for (const node of [...nodes].reverse()) left.push({ node, into, around: aroundEach(node) });
            };

            // into: the copy it is read into. around: the look of the element it is in, with its layout, as layoutOf says,
            // and inLine, whether it is within a box that is itself a word of a line.
            const readElement = (el, into, around) => {
                if (CODE.has(el.localName)) return;
                // A drawing is known by its name; brackets are for who cannot be shown one word over another, as its
                // reader here cannot.
                if (el.localName === 'svg' || el.localName === 'rp') {
                    into.append(whole(el));
                    return;
                }
                const style = getComputedStyle(el);
                const look = lookOf(el, style, around), { hidden } = look;

                // Its choices are read as a list of them, however its own box draws them.
                const isChoice = el.localName === 'select' || el.localName === 'datalist';
                const copy = isChoice ? whole(el) : marked(el, paper.importNode(el, false));
                into.append(copy);
                if (hidden) copy.setAttribute(HIDDEN, '');
                else if (around.hidden) copy.setAttribute(HIDDEN, '{{PageMarks.Shown}}');
                const set = el === shownRoot ? null : apart(el, style, around);
                if (set) copy.setAttribute(APART, set);
                if (isChoice) {
                    if (hidden) copy.querySelectorAll('*').forEach(choice => choice.setAttribute(HIDDEN, ''));
                    return;
                }
                if (el.localName === 'iframe') {
                    const name = hidden ? null : nameOfFrame(el, style);
                    if (name) copy.setAttribute(FRAME, name);
                    return;
                }

                const within = {
                    ...look,
                    layout: layoutOf(style, around),
                    // Code is lines wherever it stands.
                    inLine: !/^(code|pre)$/.test(el.localName) && (around.inLine || /^inline-/.test(style.display))
                };
                const shut = { ...within, ...OUT_OF_SIGHT };
                // A component is what its shadow tree draws, with its own children where a slot of that puts them, and
                // after it those no slot does.
                if (el.shadowRoot) readLater([...el.childNodes].filter(node => !node.assignedSlot), copy, () => shut);
                const placed = el.localName === 'slot' ? el.assignedNodes() : [];
                const nodes = el.shadowRoot ? el.shadowRoot.childNodes : placed.length > 0 ? placed : el.childNodes;
                // Written to be kept, a line break is the code's even where its boxes are laid out without it.
                const isKept = /^(pre|break)/.test(style.whiteSpace);
                const blank = within.layout === null || isKept ? new Set() : blankBetween(nodes);
                const isShut = shutAway(el, style);
                readLater([...nodes].filter(node => !blank.has(node)), copy, node => isShut(node) ? shut : within);
            };

            const readText = (text, into, around) => {
                if (!around.gone || !text.data.trim() || into.getAttribute(HIDDEN) === '') {
                    into.append(text.data);
                    return;
                }
                const held = paper.createElement('span');
                held.setAttribute(HIDDEN, '');
                held.append(text.data);
                into.append(held);
            };

            const read = (el, into) => {
                left.push({ node: el, into, around: { ...IN_SIGHT, layout: null, inLine: false } });
                while (left.length > 0) {
                    const { node, into, around } = left.pop();
                    if (node.nodeType === Node.ELEMENT_NODE) readElement(node, into, around);
                    else if (node.nodeType === Node.TEXT_NODE) readText(node, into, around);
                }
            };

            let copy = paper.createDocumentFragment();
            if (shownRoot === document.documentElement) {
                read(shownRoot, copy);
                copy = copy.firstElementChild;
            } else {
                copy = marked(document.documentElement, paper.importNode(document.documentElement, false));
                for (const child of document.documentElement.children) {
                    if (child === shownRoot) read(child, copy);
                    else copy.append(whole(child));
                }
            }
            // Half a character, cut off by the page's own script, is none a reader of it takes.
            return ((document.compatMode === 'CSS1Compat' ? '<!DOCTYPE html>' : '') + copy.outerHTML).toWellFormed();
        }
        """;
}