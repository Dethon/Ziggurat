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
            if (!document.documentElement) return '';
            const HTML = 'http://www.w3.org/1999/xhtml';
            const APART = '{{PageMarks.Apart}}', HIDDEN = '{{PageMarks.Hidden}}', FRAME = '{{PageMarks.Frame}}';
            const NAMED = '{{PageMarks.Named}}', MARKS = [APART, HIDDEN, FRAME, NAMED];
            // No text of the page's.
            const CODE = new Set(['script', 'style', 'noscript', 'template']);
            // What is in them stands for them where they cannot be shown.
            const REPLACED = new Set(['canvas', 'video', 'audio']);

            const named = new Set();
            const nameIn = root => root.querySelectorAll(selector).forEach(el => named.add(el));
            if (selector) {
                try {
                    nameIn(document);
                    eachDeep(el => el.shadowRoot && nameIn(el.shadowRoot));
                } catch { /* none the browser knows, which its reader says */ }
            }

            // A document no script runs in and nothing is loaded for.
            const paper = document.implementation.createHTMLDocument('');
            // Ours to write: the page's own say nothing.
            const unmarked = copy => {
                MARKS.forEach(mark => copy.removeAttribute(mark));
                return copy;
            };
            const copied = (el, deep) => {
                const copy = unmarked(paper.importNode(el, deep));
                if (named.has(el)) copy.setAttribute(NAMED, '');
                return copy;
            };
            // Read as it is written, whatever its styles do with it.
            const whole = el => {
                const copy = copied(el, true);
                copy.querySelectorAll(MARKS.map(mark => `[${mark}]`).join()).forEach(unmarked);
                // Where scripts run it holds one text, which would be written out as words of the page.
                copy.querySelectorAll('noscript').forEach(el => el.remove());
                return copy;
            };

            const isOutOfFlow = style => style.position === 'absolute' || style.position === 'fixed';
            const isBox = style => style.display !== 'inline' && style.display !== 'contents';
            const hasNoSize = el => {
                const box = el.getBoundingClientRect();
                return box.width === 0 || box.height === 0;
            };
            // Cut to nothing: at the sides that have no size, and not at the others alone.
            const isCutAway = (el, style) => {
                if (style.overflowX === 'visible' && style.overflowY === 'visible') return false;
                const box = el.getBoundingClientRect();
                return (box.width === 0 && style.overflowX !== 'visible') || (box.height === 0 && style.overflowY !== 'visible');
            };
            // Whatever is in it. See-through and in its place, it is a part that fades in as it is scrolled to; text
            // cut to a pixel is told to whoever has the page read to them, and is as shown as the rest.
            const isGone = (el, style) => style.display === 'none' || (style.opacity === '0' && isOutOfFlow(style))
                || ((style.transform !== 'none' || style.scale !== 'none') && isBox(style) && hasNoSize(el)
                    && el.offsetWidth > 0 && el.offsetHeight > 0);

            // Shut by its size rather than by its display, as an accordion is: it holds back what is laid out in it,
            // and not what is placed around it ('loose'), or on the screen itself.
            const foldOf = (el, style, around) => {
                const holdsPlaced = style.position !== 'static';
                const fold = style.position === 'fixed' || (style.position === 'absolute' && around.fold === 'loose')
                    ? null : around.fold;
                if (isBox(style) && isCutAway(el, style)) return holdsPlaced ? 'tight' : fold ?? 'loose';
                return fold && holdsPlaced ? 'tight' : fold;
            };

            // Of what is in it, the children it does not show.
            const shutAway = (el, style) => {
                if (REPLACED.has(el.localName) || style.contentVisibility === 'hidden') return () => true;
                if (el.localName !== 'details' || el.open) return () => false;
                const summary = [...el.children].find(child => child.localName === 'summary');
                return child => child !== summary;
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

            // A page not shown at all says nothing of its parts by it.
            const root = document.body || document.documentElement;
            const shownAs = getComputedStyle(root).visibility;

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

            // into: the copy it is read into. around: how the element it is in is shown. hidden, what its own words are;
            // gone, whether nothing in it can be shown again; fold, as foldOf says; layout, as layoutOf says; inLine,
            // whether it is within a box that is itself a word of a line.
            const readElement = (el, into, around) => {
                if (CODE.has(el.localName)) return;
                // A drawing is known by its name; brackets are for who cannot be shown one word over another, as its
                // reader here cannot.
                if (el.localName === 'svg' || el.localName === 'rp') {
                    into.append(whole(el));
                    return;
                }
                const style = getComputedStyle(el);
                const gone = around.gone || (el !== root && isGone(el, style));
                const fold = el === root ? null : foldOf(el, style, around);
                const hidden = gone || fold !== null
                    || (style.visibility !== shownAs && style.visibility !== 'visible' && style.visibility !== '');

                // Its choices are read as a list of them, however its own box draws them.
                const isChoice = el.localName === 'select' || el.localName === 'datalist';
                const copy = isChoice ? whole(el) : copied(el, false);
                into.append(copy);
                if (hidden) copy.setAttribute(HIDDEN, '');
                else if (around.hidden) copy.setAttribute(HIDDEN, '{{PageMarks.Shown}}');
                const set = el === root ? null : apart(el, style, around);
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
                    hidden, gone, fold,
                    layout: layoutOf(style, around),
                    // Code is lines wherever it stands.
                    inLine: !/^(code|pre)$/.test(el.localName) && (around.inLine || /^inline-/.test(style.display))
                };
                const shut = { ...within, hidden: true, gone: true };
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
                left.push({ node: el, into, around: { hidden: false, gone: false, fold: null, layout: null, inLine: false } });
                while (left.length > 0) {
                    const { node, into, around } = left.pop();
                    if (node.nodeType === Node.ELEMENT_NODE) readElement(node, into, around);
                    else if (node.nodeType === Node.TEXT_NODE) readText(node, into, around);
                }
            };

            let copy = paper.createDocumentFragment();
            if (root === document.documentElement) {
                read(root, copy);
                copy = copy.firstElementChild;
            } else {
                copy = copied(document.documentElement, false);
                for (const child of document.documentElement.children) {
                    if (child === root) read(child, copy);
                    else copy.append(whole(child));
                }
            }
            // Half a character, cut off by the page's own script, is none a reader of it takes.
            return ((document.compatMode === 'CSS1Compat' ? '<!DOCTYPE html>' : '') + copy.outerHTML).toWellFormed();
        }
        """;
}