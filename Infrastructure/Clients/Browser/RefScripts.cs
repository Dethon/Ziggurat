namespace Infrastructure.Clients.Browser;

// Looking into a page from page script, its components' open shadow roots with it. A ref may sit inside one, which
// document.querySelector does not look into (Playwright's own locators do), so every script that goes from a ref to
// its element, or asks what a selector names, what is above an element or what is at a point, starts with these.
internal static class RefScripts
{
    // eachDeep(visit, root): every element, shadow trees included, and the root itself where it is one.
    // findDeep(selector): the first match in the document or in any open shadow root under it.
    // allDeep(selector, roots): every match, the document's own first. Throws for what is no selector to the browser.
    // deepRoots(): the document and every open shadow root, for one who asks for many selectors.
    // aboveOf(el): what it is written in, a shadow root's host for what is at its top.
    // atPoint(x, y): the innermost element drawn there. focusedDeep(): the one the keyboard is in.
    public const string Deep = """
        const eachDeep = (visit, root = document) => {
            const visitIn = el => {
                visit(el);
                if (el.shadowRoot) eachDeep(visit, el.shadowRoot);
            };
            if (root.nodeType === Node.ELEMENT_NODE) visitIn(root);
            root.querySelectorAll('*').forEach(visitIn);
        };
        const deepRoots = () => {
            const roots = [document];
            eachDeep(el => { if (el.shadowRoot) roots.push(el.shadowRoot); });
            return roots;
        };
        const allDeep = (selector, roots = deepRoots()) => roots.flatMap(root => [...root.querySelectorAll(selector)]);
        const aboveOf = el => el.parentElement
            || (el.getRootNode() instanceof ShadowRoot ? el.getRootNode().host : null);
        const atPoint = (x, y) => {
            let top = document.elementFromPoint(x, y);
            for (let inner = top; inner?.shadowRoot;) {
                inner = inner.shadowRoot.elementFromPoint(x, y);
                if (!inner || inner === top) break;
                top = inner;
            }
            return top;
        };
        const focusedDeep = () => {
            let focused = document.activeElement;
            while (focused?.shadowRoot?.activeElement) focused = focused.shadowRoot.activeElement;
            return focused;
        };
        const findDeep = (selector, root = document) => {
            const hit = root.querySelector(selector);
            if (hit) return hit;
            for (const el of root.querySelectorAll('*')) {
                const inner = el.shadowRoot && findDeep(selector, el.shadowRoot);
                if (inner) return inner;
            }
            return null;
        };
        """;

    // shownWords(root): what a person could read on the page, or in one element of it, a line a block. innerText leaves
    // out what is not rendered, and what a component draws in its shadow root. Needs Deep.
    public const string ShownWords = """
        const shownWords = (root = document.body) => {
            const range = document.createRange();
            const isDrawn = node => { range.selectNodeContents(node); return range.getClientRects().length > 0; };
            const said = [root?.innerText ?? ''];
            eachDeep(el => {
                if (!el.shadowRoot) return;
                for (const node of el.shadowRoot.childNodes) {
                    if (isDrawn(node)) said.push(node.innerText ?? node.data ?? '');
                }
            }, root ?? document);
            return said.join('\n');
        };
        """;

    // A list drawn by index writes the next item into the row it already has, so after a delete the button that
    // was one item's is another's, and a ref on it would act on what nobody named. Each stamping pass keeps, on
    // the document, what every ref's element read as; read again, it tells the elements that now stand for
    // another item (web-browsing.md). Needs Deep.
    // readRefs(): writes down what the document's refs read as. reusedRefs(): the refs that changed hands since.
    public const string Reuse = """
        const oneLineOf = text => (text || '').replace(/\s+/g, ' ').trim();
        const labelOf = el => oneLineOf(el.getAttribute('aria-label') || el.textContent);
        const wordsOf = text => new Set(text.toLowerCase().split(/[^\p{L}\p{N}]+/u).filter(w => /\p{L}/u.test(w)));
        // Past this the lookalikes sit far apart, in no list.
        const MAX_ROW_TEXT = 2000;
        const rowTextOf = row => row.textContent.length > MAX_ROW_TEXT * 4 ? null : oneLineOf(row.textContent);

        // What stands around an element that has a label of its own: the first text past it on the way up.
        const aroundOf = el => {
            const label = labelOf(el);
            for (let node = aboveOf(el), up = 0; node && node !== document.body && up < 4; node = aboveOf(node), up++) {
                const text = rowTextOf(node);
                if (text === null) return null;
                if (text !== label) return text.replace(label, '');
            }
            return null;
        };

        const readRefs = () => {
            const reads = [];
            const groups = new Map();
            eachDeep(el => {
                const ref = el.getAttribute('data-ref');
                // A table's cells change with the numbers in them, and are not what is pressed.
                if (!ref || el.tagName === 'TD' || el.tagName === 'TH') return;
                const kind = el.tagName + ':' + (el.getAttribute('type') || '') + ':' + (el.getAttribute('role') || '');
                const read = { ref, el, kind, label: labelOf(el), row: null, said: null, around: null, own: null };
                reads.push(read);
                const key = kind + '\n' + read.label;
                if (!groups.has(key)) groups.set(key, []);
                groups.get(key).push(read);
            });
            for (const alike of groups.values()) {
                if (alike.length === 1) {
                    alike[0].said = alike[0].label;
                    alike[0].around = alike[0].said ? aroundOf(alike[0].el) : null;
                    continue;
                }
                // The row of one of several lookalikes: the most around it that holds no other.
                const holds = new Map();
                for (const read of alike) {
                    for (let node = read.el; node && node !== document.body; node = aboveOf(node)) {
                        holds.set(node, (holds.get(node) || 0) + 1);
                    }
                }
                for (const read of alike) {
                    for (let node = read.el; node && node !== document.body && holds.get(node) === 1; node = aboveOf(node)) {
                        read.row = node;
                    }
                    read.said = read.row ? rowTextOf(read.row) : null;
                    if (read.said !== null && read.said.length > MAX_ROW_TEXT) read.said = null;
                }
                const rows = alike.filter(read => read.said !== null);
                const common = rows.map(read => wordsOf(read.said))
                    .reduce((kept, words) => kept === null ? words : new Set([...kept].filter(w => words.has(w))), null);
                for (const read of rows) read.own = [...wordsOf(read.said)].filter(w => !common.has(w));
            }
            document.zigguratReads = reads;
        };

        const reusedRefs = () => {
            const reads = (document.zigguratReads || []).filter(read => read.said !== null);
            const now = new Map(reads.filter(read => read.el.isConnected).map(read =>
                [read, read.row ? (read.row.contains(read.el) ? rowTextOf(read.row) : null) : labelOf(read.el)]));
            // Rows are told apart from rows with the same control, labels from labels of the same kind.
            const groupOf = read => read.kind + (read.row ? '\n' + read.label : '');
            const formerly = new Map();
            for (const read of reads) {
                const key = groupOf(read) + '\n' + read.said;
                if (!formerly.has(key)) formerly.set(key, []);
                formerly.get(key).push(read);
            }
            const reused = new Set();
            const emptied = new Map();
            for (const [read, said] of now) {
                if (said === null) { reused.add(read.ref); continue; }
                if (said === read.said) continue;
                // It reads as another did, and that other reads so no more: the items moved along. Where the
                // other still does, this one only came to say the same (a second "Following").
                const others = formerly.get(groupOf(read) + '\n' + said) || [];
                if (said && others.length > 0 && others.every(other => now.get(other) !== said)
                    // Two buttons that trade "Play" and "Pause", each beside its own song, are still their own.
                    && (read.row || read.around === null || aroundOf(read.el) !== read.around)) {
                    reused.add(read.ref);
                    continue;
                }
                // Nothing left of what set its row apart. One row alone may only have been turned (a calendar's
                // month); several at once are a list drawing other items in the rows it has.
                if (read.row && read.own.length > 0) {
                    const words = wordsOf(said);
                    if (words.size > 0 && !read.own.some(w => words.has(w))) {
                        const key = groupOf(read);
                        if (!emptied.has(key)) emptied.set(key, []);
                        emptied.get(key).push(read.ref);
                    }
                }
            }
            for (const refs of emptied.values()) if (refs.length > 1) refs.forEach(ref => reused.add(ref));
            return reused;
        };
        """;
}