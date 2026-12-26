using System.Text.RegularExpressions;
using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// Whether a page is one its snapshot leaves out much of: drawn over a good part of the screen, or worked by controls
// that have no name. Only asked, never acted on, so a page that will not say is one that needs no look.
internal static partial class PageLooks
{
    // Of the screen: a map one came to takes a fifth of a wide one, among the page's text; a small chart is not
    // what its page is for.
    private const double DrawnShare = 0.15;

    // An odd icon nobody named is on most pages.
    private const int MinUnnamed = 3;
    private const double UnnamedShare = 1 / 3d;

    private static readonly TimeSpan _deadline = TimeSpan.FromSeconds(2);

    // The share of this document's own window that is a drawing, by what is seen at the points of a grid: a canvas
    // under the page, or one a consent sheet covers, is not what is in front of the reader.
    private const string DrawnShareScript =
        """
        () => {
            const COLUMNS = 16, ROWS = 9;
            const MAPS = '.leaflet-container, .gm-style, .mapboxgl-map, .maplibregl-map, .ol-viewport';
            const isDrawn = el => el.tagName === 'CANVAS' || !!el.closest('svg:not([aria-hidden=true])') || !!el.closest(MAPS);
            const covers = el => {
                if (['IMG', 'VIDEO', 'IFRAME', 'INPUT', 'TEXTAREA', 'SELECT'].includes(el.tagName)) return true;
                const style = getComputedStyle(el);
                return style.backgroundImage !== 'none' || !/^(transparent|rgba\(.*, 0\))$/.test(style.backgroundColor);
            };
            const seenAt = (root, x, y) => {
                for (const el of root.elementsFromPoint(x, y)) {
                    if (isDrawn(el)) return true;
                    if (el.shadowRoot && el.shadowRoot !== root) {
                        const inside = seenAt(el.shadowRoot, x, y);
                        if (inside !== null) return inside;
                    }
                    if (covers(el)) return false;
                }
                return null;
            };
            let drawn = 0;
            for (let c = 0; c < COLUMNS; c++) {
                for (let r = 0; r < ROWS; r++) {
                    if (seenAt(document, (c + 0.5) * innerWidth / COLUMNS, (r + 0.5) * innerHeight / ROWS)) drawn++;
                }
            }
            return drawn / (COLUMNS * ROWS);
        }
        """;

    public static async Task<PageLook?> OfAsync(IPage page, string snapshot)
    {
        try
        {
            if (await DrawnShareAsync(page).WaitAsync(_deadline) >= DrawnShare)
            {
                return new PageLook(PageLookReason.Drawn);
            }
        }
        catch (TimeoutException)
        {
        }
        catch (PlaywrightException ex) when (!BrowserSessionManager.IsConnectionClosed(ex))
        {
            // Between two documents.
        }

        var controls = ControlPattern().Matches(snapshot);
        var unnamed = controls.Count(control => !control.Groups["name"].Success);
        return unnamed >= MinUnnamed && unnamed >= controls.Count * UnnamedShare
            ? new PageLook(PageLookReason.Unnamed, unnamed)
            : null;
    }

    // A map put in a page is mostly a frame of the map's own site.
    private static async Task<double> DrawnShareAsync(IPage page)
    {
        var own = await page.EvaluateAsync<double>(DrawnShareScript);
        if (own >= DrawnShare || page.ViewportSize is not { } screen)
        {
            return own;
        }

        var framed = await Task.WhenAll(page.MainFrame.ChildFrames
            .Where(frame => !frame.IsDetached)
            .Select(frame => FramedShareAsync(frame, screen)));
        return own + framed.Sum();
    }

    private static async Task<double> FramedShareAsync(IFrame frame, PageViewportSizeResult screen)
    {
        try
        {
            if (await (await frame.FrameElementAsync()).BoundingBoxAsync() is not { } box)
            {
                return 0;
            }

            var width = Math.Min(box.X + box.Width, screen.Width) - Math.Max(box.X, 0);
            var height = Math.Min(box.Y + box.Height, screen.Height) - Math.Max(box.Y, 0);
            var share = width <= 0 || height <= 0 ? 0 : (double)width * height / (screen.Width * screen.Height);
            return share < DrawnShare ? 0 : share * await frame.EvaluateAsync<double>(DrawnShareScript);
        }
        catch (PlaywrightException ex) when (!BrowserSessionManager.IsConnectionClosed(ex))
        {
            return 0;
        }
    }

    [GeneratedRegex("""^\s*- (?:button|link|tab|menuitem)(?=[ :]|$)(?<name> ")?""", RegexOptions.Multiline)]
    private static partial Regex ControlPattern();
}