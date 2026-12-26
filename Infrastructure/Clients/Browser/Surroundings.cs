using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// What is drawn around the thing a gesture was done to: the part of the page that says whether anything came of it,
// and when it is done changing.
internal static class Surroundings
{
    private const string Around =
        """
        const tags = ['FORM','SECTION','ARTICLE','MAIN','DIALOG','FIELDSET'];
        const roles = ['dialog','form','region','listbox','menu'];
        let container = el.parentElement;
        for (let i = 0; i < 4 && container; i++) {
            if (tags.includes(container.tagName) ||
                roles.includes(container.getAttribute('role'))) break;
            container = container.parentElement;
        }
        return (container || el.parentElement || el).innerHTML.substring(0, 3000);
        """;

    private const string OfSelectorScript = $$"""
        (selector) => {
            {{RefScripts.Deep}}
            const el = findDeep(selector);
            if (!el) return '';
            {{Around}}
        }
        """;

    private const string OfElementScript = $$"""
        (el) => {
            if (!el.isConnected) return '';
            {{Around}}
        }
        """;

    // Found again on each reading: what was drawn anew under the same ref is still what the ref names.
    public static Task<string> OfAsync(AccessibilitySnapshotService.RefTarget target) =>
        ReadAsync(() => target.Frame.EvaluateAsync<string>(OfSelectorScript, target.Selector));

    public static Task<string> OfAsync(IElementHandle element) =>
        ReadAsync(() => element.EvaluateAsync<string>(OfElementScript));

    // Empty for a page between two documents, a change like any other.
    private static async Task<string> ReadAsync(Func<Task<string>> read)
    {
        try
        {
            return await read();
        }
        catch (PlaywrightException ex) when (!BrowserSessionManager.IsConnectionClosed(ex))
        {
            return "";
        }
    }
}