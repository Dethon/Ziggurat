using Infrastructure.HtmlProcessing;

namespace Infrastructure.Clients.Browser;

// The page's document as markup to be read, with what only the live page knows written in: what its styles set apart
// and hide (PageMarks), what its components draw in open shadow roots, in its place, and which frames a person can
// see. All of it on a copy: a mark on the page itself is one its own scripts are told of.
internal static class PageCopy
{
    public static Task<string> OfAsync(BoundedPage page) => page.ReadAsync(Script);

    private const string Script = $$"""
        () => {
            if (!document.documentElement) return '';
            const HTML = 'http://www.w3.org/1999/xhtml';
            const APART = '{{PageMarks.Apart}}', HIDDEN = '{{PageMarks.Hidden}}', FRAME = '{{PageMarks.Frame}}';
            // No text of the page's, and taken out of the copy by whoever reads it.
            const CODE = new Set(['script', 'style', 'noscript', 'template', 'svg']);
            // What is in them stands for them where they cannot be shown.
            const REPLACED = new Set(['canvas', 'video', 'audio']);

            // A document no script runs in and nothing is loaded for.
            const paper = document.implementation.createHTMLDocument('');
            const copied = node => {
                const copy = paper.importNode(node, true);
                if (copy.nodeType !== Node.ELEMENT_NODE) return copy;
                const all = selector => [copy, ...copy.querySelectorAll(selector)].filter(el => el.matches(selector));
                // Ours to write: the page's own say nothing.
                for (const mark of [APART, HIDDEN, FRAME]) all(`[${mark}]`).forEach(el => el.removeAttribute(mark));
                // Where scripts run it holds one text, which would be written out as words of the page.
                all('noscript').forEach(el => el.replaceChildren());
                return copy;
            };
            // A component's own children, and their copies, until one of its slots places them.
            const unplaced = new Map();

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

            // around: how the element it is in is shown. hidden, what its own words are; gone, whether nothing in it can
            // be shown again; fold, as foldOf says; layout, as layoutOf says; inLine, whether it is within a box that is
            // itself a word of a line.
            const readElement = (el, copy, around) => {
                // Brackets for who cannot be shown one word over another, as its reader here cannot.
                if (CODE.has(el.localName) || el.localName === 'rp') return;
                const style = getComputedStyle(el);
                const gone = around.gone || (el !== root && isGone(el, style));
                const fold = el === root ? null : foldOf(el, style, around);
                const hidden = gone || fold !== null
                    || (style.visibility !== shownAs && style.visibility !== 'visible' && style.visibility !== '');
                if (hidden) copy.setAttribute(HIDDEN, '');
                else if (around.hidden) copy.setAttribute(HIDDEN, '{{PageMarks.Shown}}');

                const set = el === root ? null : apart(el, style, around);
                if (set) copy.setAttribute(APART, set);

                if (el.localName === 'iframe') {
                    const name = hidden ? null : nameOfFrame(el, style);
                    if (name) copy.setAttribute(FRAME, name);
                    return;
                }
                // Its choices are read as a list of them, however its own box draws them.
                if (el.localName === 'select' || el.localName === 'datalist') {
                    if (hidden) copy.querySelectorAll('*').forEach(choice => choice.setAttribute(HIDDEN, ''));
                    return;
                }

                const within = {
                    hidden, gone, fold,
                    layout: layoutOf(style, around),
                    inLine: around.inLine || /^inline-/.test(style.display)
                };
                if (el.shadowRoot) {
                    readComponent(el, copy, within);
                } else {
                    const placed = el.localName === 'slot' ? el.assignedNodes() : [];
                    if (placed.length > 0) {
                        copy.replaceChildren(...placed.map(node => unplaced.get(node)).filter(Boolean));
                        placed.forEach(node => unplaced.delete(node));
                    }
                    readChildren(placed.length > 0 ? placed : el.childNodes, copy.childNodes, within, shutAway(el, style));
                }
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

            const readChildren = (nodes, copies, within, isShut) => {
                const beside = [...copies];
                const blank = within.layout === null ? new Set() : blankBetween(nodes);
                [...nodes].forEach((node, i) => {
                    if (blank.has(node)) beside[i].remove();
                    else readNode(node, beside[i], isShut(node) ? { ...within, hidden: true, gone: true } : within);
                });
            };

            const readNode = (node, copy, around) => {
                if (node.nodeType === Node.ELEMENT_NODE) {
                    readElement(node, copy, around);
                } else if (node.nodeType === Node.TEXT_NODE && around.gone && node.data.trim()
                           && !copy.parentElement?.hasAttribute(HIDDEN)) {
                    const held = paper.createElement('span');
                    held.setAttribute(HIDDEN, '');
                    copy.replaceWith(held);
                    held.append(copy);
                }
            };

            // Its shadow tree in the place of its own children, each of them where a slot puts it, and after it
            // those no slot does.
            const readComponent = (host, copy, within) => {
                const own = [...host.childNodes], ownCopies = [...copy.childNodes];
                own.forEach((node, i) => unplaced.set(node, ownCopies[i]));
                const drawn = [...host.shadowRoot.childNodes];
                copy.replaceChildren(...drawn.map(copied));
                readChildren(drawn, copy.childNodes, within, () => false);
                for (const node of own.filter(node => unplaced.has(node))) {
                    const left = unplaced.get(node);
                    unplaced.delete(node);
                    copy.append(left);
                    readNode(node, left, { ...within, hidden: true, gone: true });
                }
            };

            const copy = copied(document.documentElement);
            readElement(root, root === document.documentElement ? copy : copy.querySelector('body, frameset'),
                { hidden: false, gone: false, fold: null, layout: null, inLine: false });
            // Half a character, cut off by the page's own script, is none a reader of it takes.
            return ((document.compatMode === 'CSS1Compat' ? '<!DOCTYPE html>' : '') + copy.outerHTML).toWellFormed();
        }
        """;
}