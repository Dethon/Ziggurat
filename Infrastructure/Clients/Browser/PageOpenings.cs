using System.Text.Json;
using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// How a page a gesture led to begins, so reading it takes no second call.
internal static class PageOpenings
{
    // The page's own part where it names one that says anything: a site's menus come first in its body and
    // would be all an opening held.
    private const string PageOpeningScript =
        """
        () => {
            const own = [...document.querySelectorAll('main, [role="main"]')]
                .map(el => el.innerText.trim()).find(text => text.length > 0);
            const text = own ?? (document.body ? document.body.innerText.trim() : '');
            return { title: document.title, text: text.replace(/\n{3,}/g, '\n\n') };
        }
        """;

    public static async Task<PageOpening?> OfAsync(IPage page)
    {
        try
        {
            var read = await page.EvaluateAsync<JsonElement>(PageOpeningScript);
            var text = read.GetProperty("text").GetString() ?? "";
            var title = read.GetProperty("title").GetString();
            if (text.Length <= PageOpening.MaxLength)
            {
                return new PageOpening(title, text, false);
            }

            // Cut between words, where there is a gap to cut at.
            var cut = text.LastIndexOfAny([' ', '\n'], PageOpening.MaxLength - 1);
            return new PageOpening(title, text[..(cut > PageOpening.MaxLength / 2 ? cut : PageOpening.MaxLength)], true);
        }
        catch (PlaywrightException ex) when (!BrowserSessionManager.IsConnectionClosed(ex))
        {
            // On its way somewhere else again: the snapshot and the address still answer.
            return null;
        }
    }
}