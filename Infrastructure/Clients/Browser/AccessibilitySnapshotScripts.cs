using Domain.Contracts;

namespace Infrastructure.Clients.Browser;

// What AccessibilitySnapshotService runs in a document to read it: its tree as a person's screen reader would
// be told it, each element that can be acted on stamped with its ref. It answers the tree's nodes (SnapshotNode),
// and leaves how they read to whoever asked.
internal static class AccessibilitySnapshotScripts
{
    // On a frame's element while its own document is read.
    public const string FrameSlotAttribute = "data-frame-slot";

    // Written on a node beside its stamp, where a copy of the node does not carry it.
    public const string StampedProperty = "zigguratRef";

    public static readonly string Snapshot = $$"""
        (args) => {
            const selectorScope = typeof args === 'string' ? args : args?.scope;
            const preserveRefs = args?.preserveRefs === true;
            // Augment keeps every ref already stamped and numbers only elements without one.
            const augmentRefs = args?.augmentRefs === true;
            const startNumber = args?.startNumber ?? 1;
            const near = args?.near;
            // No number past this many is drawn here: whoever runs the script may stop waiting for it, and
            // must know the most it can have written by then.
            const maxStamps = args?.maxStamps ?? null;
            const slotToken = args?.slotToken ?? '';
            // Whether the keyboard is in this document at all. A frame's own word on it is not asked: a frame
            // left keeps the element it last had active, and only the document around it knows it was left.
            const holdsFocus = args?.holdsFocus === true;
            let cut = false;
            const maskedPassword = '{{AccessibilitySnapshotService.MaskedPassword}}';
            const maskedCard = '{{AccessibilitySnapshotService.MaskedCard}}';
            const maskedCode = '{{AccessibilitySnapshotService.MaskedCode}}';
            const MIN_FRAME_SIDE = 30;
            {{RefScripts.Deep}}
            {{RefScripts.Reuse}}
            {{PageShown.Script}}
            if (!preserveRefs && !augmentRefs) {
                eachDeep(el => el.removeAttribute('data-ref'));
            }
            // One that came to stand for another item is numbered as the new thing it is.
            const reused = preserveRefs ? new Set() : reusedRefs();
            if (reused.size > 0) {
                eachDeep(el => { if (reused.has(el.getAttribute('data-ref'))) el.removeAttribute('data-ref'); });
            }
            let refCounter = 0;

            // A page that copies a stamped node copies its stamp, but not what this script wrote on the node
            // itself: the node it stamped keeps the number, and where none says so, the first in the document.
            const owners = new Map();
            // The attribute is the page's to write too: only a number drawn before this look can be a ref, and one
            // made up may be too long to be a number at all, or be spelled as another's with a zero before it.
            const isRef = ref => /^e-[1-9]\d{0,8}$/.test(ref) && (preserveRefs || Number(ref.slice(2)) < startNumber);
            if (preserveRefs || augmentRefs) {
                eachDeep(el => {
                    const ref = el.getAttribute('data-ref');
                    if (!isRef(ref)) return;
                    const held = owners.get(ref);
                    if (!held || (el.{{StampedProperty}} === ref && held.{{StampedProperty}} !== ref)) owners.set(ref, el);
                });
            }

            const focused = holdsFocus ? focusedDeep() : null;

            const implicitRoles = {
                'A': (el) => el.hasAttribute('href') ? 'link' : null,
                'BUTTON': () => 'button',
                'INPUT': (el) => {
                    const type = (el.getAttribute('type') || 'text').toLowerCase();
                    return ({ text:'textbox', search:'searchbox', email:'textbox', password:'textbox',
                        tel:'textbox', url:'textbox', number:'spinbutton', checkbox:'checkbox',
                        radio:'radio', range:'slider', submit:'button', reset:'button',
                        button:'button', image:'button' })[type] || 'textbox';
                },
                'SELECT': () => 'combobox',
                'TEXTAREA': () => 'textbox',
                'H1': () => 'heading', 'H2': () => 'heading', 'H3': () => 'heading',
                'H4': () => 'heading', 'H5': () => 'heading', 'H6': () => 'heading',
                'IMG': () => 'img',
                'NAV': () => 'navigation', 'MAIN': () => 'main',
                'HEADER': () => 'banner', 'FOOTER': () => 'contentinfo',
                'ASIDE': () => 'complementary', 'FORM': () => 'form',
                'TABLE': () => 'table', 'THEAD': () => 'rowgroup', 'TBODY': () => 'rowgroup',
                'TH': () => 'columnheader', 'TD': () => 'cell', 'TR': () => 'row',
                'UL': () => 'list', 'OL': () => 'list', 'LI': () => 'listitem',
                'OPTION': () => 'option', 'DIALOG': () => 'dialog',
                'DETAILS': () => 'group', 'SUMMARY': () => 'button',
                'PROGRESS': () => 'progressbar', 'METER': () => 'meter'
            };

            const interactiveRoles = new Set([
                'button','link','textbox','searchbox','combobox','checkbox','radio',
                'slider','spinbutton','switch','tab','menuitem','menuitemcheckbox',
                'menuitemradio','option','treeitem'
            ]);

            const structuralRoles = new Set([
                'heading','navigation','main','banner','contentinfo','complementary',
                'form','dialog','list','listitem','table','row','cell','columnheader',
                'img','group','tablist','tabpanel','menu','menubar','toolbar','tree',
                'grid','listbox','progressbar','meter','alert','status','region','rowgroup'
            ]);

            // An id names an element of the same tree: a shadow root's ids are its own.
            function byId(el, id) {
                const root = el.getRootNode();
                return root.getElementById ? root.getElementById(id) : document.getElementById(id);
            }

            // What a person sees inside el, in the order shown: a component's shadow tree stands in for its own
            // children, which show only where one of its slots places them.
            function shownChildren(el) {
                if (el.tagName === 'SLOT') {
                    const placed = el.assignedElements();
                    return placed.length > 0 ? placed : Array.from(el.children);
                }
                return Array.from((el.shadowRoot || el).children);
            }

            // The element made editable, not what is inside it: a rich-text box is a div with no role of its own.
            function isEditingHost(el) {
                const editable = el.getAttribute('contenteditable');
                return editable !== null && editable !== 'false' && el.isContentEditable;
            }

            function getRole(el) {
                const explicit = el.getAttribute('role');
                if (explicit) return explicit;
                if (isEditingHost(el)) return 'textbox';
                const fn = implicitRoles[el.tagName];
                return fn ? fn(el) : null;
            }

            function getName(el) {
                const ariaLabel = el.getAttribute('aria-label');
                if (ariaLabel) return ariaLabel.trim();

                const labelledBy = el.getAttribute('aria-labelledby');
                if (labelledBy) {
                    const text = labelledBy.split(/\s+/)
                        .map(id => byId(el, id)?.textContent?.trim())
                        .filter(Boolean).join(' ');
                    if (text) return text;
                }

                if (el.id) {
                    const label = el.getRootNode().querySelector(`label[for="${CSS.escape(el.id)}"]`);
                    if (label) return label.textContent.trim();
                }

                // A label around several things names its field alone, not a select's options or a link in it.
                const parentLabel = el.closest('label');
                if (parentLabel && parentLabel !== el && (parentLabel.control ?? el) === el) {
                    const clone = parentLabel.cloneNode(true);
                    clone.querySelectorAll('input,select,textarea').forEach(c => c.remove());
                    const text = clone.textContent.trim();
                    if (text) return text;
                }

                const placeholder = el.getAttribute('placeholder');
                if (placeholder) return placeholder.trim();

                const title = el.getAttribute('title');
                if (title) return title.trim();

                let role = getRole(el);
                if (!role || (!interactiveRoles.has(role) && !structuralRoles.has(role))) {
                    role = inferClickable(el) || role;
                }
                if (['button','link','heading','tab','menuitem','option','cell','columnheader','listitem','alert','status'].includes(role)) {
                    const text = el.textContent?.trim();
                    if (text && text.length <= 80) return text;
                    if (text) return text.substring(0, 77) + '...';
                }

                if (el.tagName === 'IMG') return el.getAttribute('alt')?.trim() || null;
                return null;
            }

            function getState(el) {
                const s = [];
                if (el.getAttribute('aria-expanded') === 'true') s.push('expanded');
                if (el.getAttribute('aria-expanded') === 'false') s.push('collapsed');
                // :disabled, for what a fieldset disables around it (all but what its legend holds).
                if (el.matches(':disabled') || el.hasAttribute('disabled') || el.getAttribute('aria-disabled') === 'true') s.push('disabled');
                if (el.hasAttribute('required') || el.getAttribute('aria-required') === 'true') s.push('required');
                if (el.getAttribute('aria-checked') === 'true' || el.checked) s.push('checked');
                if (el.getAttribute('aria-selected') === 'true' || el.selected) s.push('selected');
                if (el.getAttribute('aria-pressed') === 'true') s.push('pressed');
                if (el.hasAttribute('readonly') || el.getAttribute('aria-readonly') === 'true') s.push('readonly');
                for (const fact of fieldFacts(el)) s.push(fact);
                const refusal = invalidReason(el);
                if (refusal !== null) s.push(refusal ? 'invalid: ' + refusal : 'invalid');
                const hm = el.tagName.match(/^H(\d)$/);
                if (hm) s.push('level=' + hm[1]);
                return s;
            }

            // What a field will take, where its role does not say: a date box is a "textbox" that fills only in
            // one format, and the bounds, length and pattern a value must meet are otherwise learnt by failing.
            const valueFormats = { date: 'yyyy-mm-dd', time: 'hh:mm', 'datetime-local': 'yyyy-mm-ddThh:mm',
                month: 'yyyy-mm', week: 'yyyy-Www' };
            const namedTypes = new Set(['email','tel','url','number','file','color','range','password']);

            function fieldFacts(el) {
                const facts = [];
                const type = el.tagName === 'INPUT' ? (el.getAttribute('type') || 'text').toLowerCase() : null;
                if (type && valueFormats[type]) facts.push('format=' + valueFormats[type]);
                else if (type && namedTypes.has(type)) facts.push('type=' + type);
                if (type || el.tagName === 'TEXTAREA') {
                    for (const bound of ['min','max','maxlength','pattern']) {
                        const limit = el.getAttribute(bound);
                        if (limit) facts.push(bound + '=' + (limit.length > 40 ? limit.substring(0, 37) + '...' : limit));
                    }
                }
                if ((type === 'file' || el.tagName === 'SELECT') && el.multiple) facts.push('multiple');
                const opens = el.getAttribute('aria-haspopup');
                if (opens && opens !== 'false') facts.push('opens=' + (opens === 'true' ? 'menu' : opens));
                return facts;
            }

            // Why a field stands refused, or null: the page's own word (aria-invalid, with the message it points
            // at), else the browser's once the person has tried the form. The browser says it in a bubble that
            // is in no document, so a refused submit read as a click that did nothing. Not validity alone: every
            // empty required field is invalid before anyone has touched it.
            function invalidReason(el) {
                let refused = el.getAttribute('aria-invalid') === 'true';
                let reason = '';
                if (refused) {
                    const told = el.getAttribute('aria-errormessage');
                    reason = (told && byId(el, told)?.textContent?.trim()) || '';
                }
                if (!refused && typeof el.validationMessage === 'string') {
                    try { refused = el.matches(':user-invalid'); } catch (e) { refused = false; }
                }
                if (!refused) return null;
                reason = (reason || el.validationMessage || '').replace(/\s+/g, ' ').trim();
                return reason.length > 120 ? reason.substring(0, 117) + '...' : reason;
            }

            // A secret reads only as filled, whoever typed it: the model, a handoff or the page itself. By what
            // the field says it is for too: a password being shown is a text box, and a code always was one.
            const secretUses = { 'current-password': maskedPassword, 'new-password': maskedPassword,
                'one-time-code': maskedCode, 'cc-csc': maskedCode, 'cc-number': maskedCard };

            function maskOf(el) {
                if (el.tagName !== 'INPUT') return null;
                if ((el.type || '').toLowerCase() === 'password') return maskedPassword;
                const uses = (el.getAttribute('autocomplete') || '').toLowerCase().split(/\s+/);
                return uses.map(use => secretUses[use]).find(Boolean) || null;
            }

            function getValue(el) {
                const mask = maskOf(el);
                if (mask) return el.value ? mask : null;
                if (el.tagName === 'INPUT' || el.tagName === 'TEXTAREA') return el.value || null;
                if (isEditingHost(el)) {
                    const written = (el.innerText || '').replace(/\s+/g, ' ').trim();
                    return written.length > 200 ? written.substring(0, 197) + '...' : written || null;
                }
                if (el.tagName === 'SELECT') {
                    const opt = el.options[el.selectedIndex];
                    return opt ? opt.text : null;
                }
                return null;
            }

            // Left out with all that is in it: what a screen reader is told nothing of.
            function isLeftOut(el, style) {
                return ['SCRIPT', 'STYLE', 'NOSCRIPT'].includes(el.tagName)
                    || el.hidden || el.getAttribute('aria-hidden') === 'true' || style.display === 'none';
            }

            // No looser than Playwright's visible (both box dimensions positive): web_action resolves a
            // ref with WaitForAsync(Visible, 15s), so a 120x0 wrapper would be a 15-second dead wait.
            function isVisible(el) {
                const rect = el.getBoundingClientRect();
                return rect.width > 0 && rect.height > 0;
            }

            function inferClickable(el) {
                if (getComputedStyle(el).cursor !== 'pointer') return null;
                const rect = el.getBoundingClientRect();
                if (rect.width === 0 || rect.height === 0) return null;
                // Skip large containers — real buttons are compact
                if (rect.width > 500 && rect.height > 100) return null;
                const text = el.textContent?.trim();
                if (!text || text.length > 40) return null;
                // Skip if it contains interactive children (they'll get their own refs)
                if (el.querySelector('a,button,input,select,textarea,[role="button"],[role="link"]')) return null;
                return 'button';
            }

            // A frame is another document, which this script cannot read: it is marked with a slot (see list), and
            // whoever runs the script puts that document's own tree under it. One nobody can see (a tracker's
            // pixel) is nobody's to act in.
            function frameNode(el) {
                const box = el.getBoundingClientRect();
                if (box.width < MIN_FRAME_SIDE || box.height < MIN_FRAME_SIDE) return null;
                const name = el.getAttribute('title') || el.getAttribute('aria-label') || el.getAttribute('name');
                return { role: 'iframe', name: name ? name.trim() : null, ref: null, frame: el, children: [] };
            }

            // around: the look of what it is in (PageShown). What the page holds in a part that is shut is listed, and
            // marked as that: the ref it has is the one it is acted on by once that part is open.
            function buildTree(el, around) {
                const style = getComputedStyle(el);
                if (isLeftOut(el, style)) return null;
                const look = lookOf(el, style, around);
                // Not shown itself, it may hold what is.
                const isUnseen = style.visibility === 'hidden';
                if (el.tagName === 'IFRAME' || el.tagName === 'FRAME') {
                    const frame = isUnseen ? null : frameNode(el);
                    return frame && { ...frame, hidden: look.hidden };
                }
                let role = isUnseen ? null : getRole(el);
                if (!isUnseen && (!role || (!interactiveRoles.has(role) && !structuralRoles.has(role)))) {
                    role = inferClickable(el) || role;
                }
                const isShut = shutAway(el, style);
                // What is written in an editable element is its value, not a tree of its own.
                const children = isEditingHost(el)
                    ? []
                    : shownChildren(el).map(c => buildTree(c, isShut(c) ? OUT_OF_SIGHT : look)).filter(Boolean);

                if (!role && children.length === 1) return children[0];
                if (!role && children.length === 0) return null;

                const isKnown = role && (interactiveRoles.has(role) || structuralRoles.has(role));
                const clickableStructural = new Set(['cell','listitem','columnheader']);

                if (isKnown) {
                    let ref = null;
                    if ((interactiveRoles.has(role) || clickableStructural.has(role)) && isVisible(el)) {
                        const existing = el.getAttribute('data-ref');
                        if (existing && owners.get(existing) === el) {
                            ref = Number(existing.slice(2));
                        } else if (maxStamps !== null && refCounter >= maxStamps) {
                            cut = true;
                        } else {
                            refCounter++;
                            // A look that numbers nothing says so: a made-up number could be another's.
                            ref = preserveRefs ? {{SnapshotNode.Unnumbered}} : startNumber + refCounter - 1;
                            if (!preserveRefs) {
                                el.setAttribute('data-ref', 'e-' + ref);
                                el.{{StampedProperty}} = 'e-' + ref;
                            }
                        }
                    }

                    return { role, name: getName(el), state: getState(el), hidden: look.hidden, focused: el === focused,
                             value: getValue(el), ref, children };
                }

                return children.length > 0 ? { role: null, children } : null;
            }

            // What a control belongs to, for a look at just that: the nearest thing around it a person would
            // call one piece of the page.
            const regionRoles = new Set(['form','dialog','alertdialog','row','table','grid','list','listbox','menu',
                'menubar','toolbar','tablist','tabpanel','group','radiogroup','tree','navigation','main','banner',
                'contentinfo','complementary','region','search','article']);

            function regionAround(el) {
                for (let node = aboveOf(el); node && node !== document.body; node = aboveOf(node)) {
                    if (regionRoles.has(getRole(node))) return node;
                }
                return document.body;
            }

            // A name, a value and what a field takes are the page's to write, and a listing is read by its lines:
            // whatever is written in one stays on its own. A cut through a character leaves half of it, which
            // no reader of JSON takes.
            const oneLine = text => String(text).replace(/\s+/g, ' ').trim().toWellFormed();
            const unbroken = text => text.replace(/[\r\n]+/g, ' ').toWellFormed();

            // An unnamed, refless list or item only nests what is in it deeper.
            const collapseRoles = new Set(['list','listitem']);
            const saysNothing = node => !node.role
                || (collapseRoles.has(node.role) && node.ref === null && !node.name
                    && node.state.length === 0 && !node.focused && !node.value);

            // The tree as a flat run of nodes, each with its depth: a page nests deeper than JSON is read. What
            // a node has none of is left out. A frame's slot is its place in `frames`, which says where its node is.
            const nodes = [], frames = [];
            let focusedFrame;

            function list(node, depth) {
                if (!node) return;
                const skipped = saysNothing(node);
                if (node.frame) {
                    if (node.frame === focused) focusedFrame = frames.length;
                    node.frame.setAttribute('{{FrameSlotAttribute}}', slotToken + ':' + frames.length);
                    frames.push(nodes.length);
                }
                if (!skipped) {
                    const state = [...(node.hidden ? ['hidden'] : []), ...(node.state ?? []).map(unbroken)];
                    nodes.push({
                        depth, role: node.role, name: node.name ? oneLine(node.name) : undefined, ref: node.ref ?? undefined,
                        value: node.value ? oneLine(node.value) : undefined,
                        state: state.length > 0 ? state : undefined,
                        focused: node.focused || undefined
                    });
                }
                for (const child of node.children) list(child, skipped ? depth : depth + 1);
            }

            // As text of our own: Playwright names the type of every value it carries, which nearly doubled the size
            // of a page of thousands of nodes, and the time it took.
            const told = answer => JSON.stringify({ nodes, frames, stamped: refCounter, ...answer });

            let matched, roots = [document.body];
            if (near) {
                // One that changed hands lost its number above, and is no more the thing asked about.
                const el = findDeep(near);
                if (!el) return told({ refusal: '{{nameof(SnapshotRefusal.RefGone)}}' });
                roots = [regionAround(el)];
            } else if (selectorScope) {
                try {
                    const named = new Set(allDeep(selectorScope));
                    matched = [];
                    eachDeep(el => { if (named.has(el)) matched.push(el); });
                } catch {
                    // Written blind, and often in another tool's dialect (":has-text"): the caller's to mend.
                    return told({ refusal: '{{nameof(SnapshotRefusal.InvalidSelector)}}' });
                }
                if (matched.length === 0) return told({ matched: 0 });
                // One inside another is listed in it already; listed again, its frames would be marked twice.
                const named = new Set(matched);
                roots = matched.filter(root => {
                    let above = shownIn(root);
                    while (above && !named.has(above)) above = shownIn(above);
                    return !above;
                });
            }
            for (const root of roots) list(buildTree(root, lookAround(root)), 0);
            // What the refs read as is written down with the numbers.
            if (!preserveRefs) readRefs();
            return told({ matched: matched?.length, cut, focusedFrame });
        }
        """;
}