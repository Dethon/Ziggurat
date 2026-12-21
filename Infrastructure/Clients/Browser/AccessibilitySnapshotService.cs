using System.Text.Json;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

public class AccessibilitySnapshotService
{
    // What a filled password field reads as, in every snapshot and every action's diff. Fixed,
    // so it says nothing of the length either.
    public const string MaskedPassword = "(password hidden)";

    private const string SnapshotScript = $$"""
        (args) => {
            const selectorScope = typeof args === 'string' ? args : args?.scope;
            const preserveRefs = args?.preserveRefs === true;
            // Augment keeps every ref already stamped and numbers only elements without one.
            const augmentRefs = args?.augmentRefs === true;
            // A page that copies a stamped node copies its stamp: the first in the document keeps the number.
            const keptRefs = new Set();
            const startNumber = args?.startNumber ?? 1;
            const maskedPassword = '{{MaskedPassword}}';
            {{RefScripts.Deep}}
            if (!preserveRefs && !augmentRefs) {
                eachDeep(el => el.removeAttribute('data-ref'));
            }
            let refCounter = 0;
            let listedRefs = 0;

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

                const parentLabel = el.closest('label');
                if (parentLabel && parentLabel !== el) {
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
                if (el.hasAttribute('disabled') || el.getAttribute('aria-disabled') === 'true') s.push('disabled');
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

            // A password reads only as filled, whoever typed it: the model, a handoff or the page itself.
            function getValue(el) {
                if (el.tagName === 'INPUT' && (el.type || '').toLowerCase() === 'password') {
                    return el.value ? maskedPassword : null;
                }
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

            function isHidden(el) {
                if (el.tagName === 'SCRIPT' || el.tagName === 'STYLE' || el.tagName === 'NOSCRIPT') return true;
                if (el.hidden || el.getAttribute('aria-hidden') === 'true') return true;
                const cs = getComputedStyle(el);
                return cs.display === 'none' || cs.visibility === 'hidden';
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

            function buildTree(el) {
                if (isHidden(el)) return null;
                let role = getRole(el);
                if (!role || (!interactiveRoles.has(role) && !structuralRoles.has(role))) {
                    role = inferClickable(el) || role;
                }
                // What is written in an editable element is its value, not a tree of its own.
                const children = isEditingHost(el)
                    ? []
                    : shownChildren(el).map(c => buildTree(c)).filter(Boolean);

                if (!role && children.length === 1) return children[0];
                if (!role && children.length === 0) return null;

                const isKnown = role && (interactiveRoles.has(role) || structuralRoles.has(role));
                const clickableStructural = new Set(['cell','listitem','columnheader']);

                if (isKnown) {
                    let ref = null;
                    if ((interactiveRoles.has(role) || clickableStructural.has(role)) && isVisible(el)) {
                        const existing = el.getAttribute('data-ref');
                        if ((preserveRefs || augmentRefs) && existing && !keptRefs.has(existing)) {
                            ref = existing;
                            keptRefs.add(existing);
                        } else {
                            refCounter++;
                            ref = 'e-' + (startNumber + refCounter - 1);
                            if (!preserveRefs) el.setAttribute('data-ref', ref);
                        }
                        listedRefs++;
                    }

                    return { role, name: getName(el), state: getState(el),
                             value: getValue(el), ref, children };
                }

                return children.length > 0 ? { role: null, children } : null;
            }

            const collapseRoles = new Set(['list','listitem']);

            function format(node, indent) {
                if (!node) return '';
                if (!node.role) {
                    return node.children.map(c => format(c, indent)).filter(Boolean).join('\n');
                }
                // Collapse unnamed, refless list/listitem wrappers to reduce nesting noise
                if (collapseRoles.has(node.role) && !node.ref && !node.name
                    && node.state.length === 0 && !node.value) {
                    return node.children.map(c => format(c, indent)).filter(Boolean).join('\n');
                }
                let line = '  '.repeat(indent) + '- ' + node.role;
                if (node.name) line += ' "' + node.name.replace(/"/g, '\\"') + '"';
                if (node.ref) line += ' [ref=' + node.ref + ']';
                if (node.value) line += ': ' + node.value;
                for (const s of node.state) line += ' [' + s + ']';
                const cl = node.children.map(c => format(c, indent + 1)).filter(Boolean);
                return cl.length > 0 ? line + '\n' + cl.join('\n') : line;
            }

            if (!selectorScope) {
                const tree = buildTree(document.body);
                return { snapshot: tree ? format(tree, 0) : '', refCount: listedRefs, stamped: refCounter };
            }
            const roots = [...document.querySelectorAll(selectorScope)];
            if (roots.length === 0) return { snapshot: '', refCount: 0, stamped: 0, matched: 0 };
            const parts = roots.map(r => buildTree(r)).filter(Boolean).map(t => format(t, 0)).filter(Boolean);
            return { snapshot: parts.join('\n'), refCount: listedRefs, stamped: refCounter, matched: roots.length };
        }
        """;

    public async Task<SnapshotCaptureResult> CaptureAsync(
        IPage page, string? selectorScope, string sessionId, bool preserveRefs = false,
        int startNumber = 1, bool augmentRefs = false)
    {
        var args = selectorScope is not null || preserveRefs || augmentRefs || startNumber != 1
            ? new { scope = selectorScope, preserveRefs, augmentRefs, startNumber }
            : null;

        var result = await page.EvaluateAsync<JsonElement>(SnapshotScript, args);
        var snapshot = result.GetProperty("snapshot").GetString() ?? "";
        var refCount = result.GetProperty("refCount").GetInt32();
        var stamped = result.GetProperty("stamped").GetInt32();
        int? matched = result.TryGetProperty("matched", out var m) ? m.GetInt32() : null;
        return new SnapshotCaptureResult(snapshot, refCount, stamped, matched);
    }

    // What a person could read on the page, a line a block: innerText leaves out what is not rendered.
    private const string VisibleTextScript = "() => document.body ? document.body.innerText : ''";

    public async Task<string> VisibleTextAsync(IPage page) => await page.EvaluateAsync<string>(VisibleTextScript);

    public static ILocator ResolveRef(IPage page, string @ref)
        => page.Locator($"[data-ref='{@ref}']");

    // RefCount is every ref the snapshot lists, Stamped those this pass numbered: the lease commits the second.
    // Matched is how many elements the selector scope named; null when there was no scope.
    public record SnapshotCaptureResult(string Snapshot, int RefCount, int Stamped, int? Matched = null);
}