namespace Infrastructure.Clients.Browser;

// Finding a stamped element from page script. A ref may sit inside a component's open shadow root, which
// document.querySelector does not look into (Playwright's own locators do), so every script that goes from
// a ref to its element starts with these.
internal static class RefScripts
{
    // findDeep(selector): the first match in the document or in any open shadow root under it.
    // eachDeep(visit): every element, shadow trees included.
    public const string Deep = """
        const eachDeep = (visit, root = document) => {
            for (const el of root.querySelectorAll('*')) {
                visit(el);
                if (el.shadowRoot) eachDeep(visit, el.shadowRoot);
            }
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
}