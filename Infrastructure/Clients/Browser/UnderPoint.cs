using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// What is drawn at a point of the screen, so a gesture that missed is seen to have: its ref where it has one, and
// what it is. Held as the element itself, so it can be asked again after the gesture.
internal sealed class UnderPoint
{
    private const int MaxFrameDepth = 3;

    private const string AtScript =
        """
        ([x, y]) => {
            if (x < 0 || y < 0 || x >= innerWidth || y >= innerHeight) return null;
            let el = document.elementFromPoint(x, y);
            for (let inner = el; inner?.shadowRoot;) {
                inner = inner.shadowRoot.elementFromPoint(x, y);
                if (!inner || inner === el) break;
                el = inner;
            }
            return el || document.documentElement;
        }
        """;

    // Where a frame's own document starts, in the document around it.
    private const string FrameOriginScript =
        """
        el => {
            const box = el.getBoundingClientRect(), style = getComputedStyle(el);
            return [box.left + el.clientLeft + parseFloat(style.paddingLeft), box.top + el.clientTop + parseFloat(style.paddingTop)];
        }
        """;

    // Null once it has left the page.
    private const string NameScript =
        """
        el => {
            if (!el.isConnected) return null;
            let stamped = el;
            while (stamped && !stamped.getAttribute('data-ref')) {
                stamped = stamped.parentElement || stamped.getRootNode().host || null;
            }
            const named = stamped || el;
            const words = (named.getAttribute('aria-label') || named.innerText || '').trim().replace(/\s+/g, ' ');
            return (stamped ? stamped.getAttribute('data-ref') + ', ' : '') + 'a ' + named.tagName.toLowerCase()
                + (words ? ' saying "' + words.substring(0, 60) + '"' : '');
        }
        """;

    private readonly IElementHandle _element;
    private readonly string _name;

    private UnderPoint(IFrame frame, IElementHandle element, string name) =>
        (Frame, _element, _name) = (frame, element, name);

    // The document it is in.
    public IFrame Frame { get; }

    // Null off the screen.
    public static async Task<UnderPoint?> AtAsync(IPage page, PagePoint point)
    {
        if (await HandleAsync(page.MainFrame, point.X, point.Y) is not { } element)
        {
            return null;
        }

        var holder = page.MainFrame;
        double x = point.X, y = point.Y;
        for (var depth = 0; depth < MaxFrameDepth && await element.ContentFrameAsync() is { } frame; depth++)
        {
            var origin = await element.EvaluateAsync<double[]>(FrameOriginScript);
            (x, y) = (x - origin[0], y - origin[1]);
            if (await HandleAsync(frame, x, y) is not { } inner)
            {
                break;
            }

            (holder, element) = (frame, inner);
        }

        return new UnderPoint(holder, element, await element.EvaluateAsync<string?>(NameScript) ?? "nothing");
    }

    // As it is now where it still stands, else as it was when it was found.
    public async Task<string> NameAsync()
    {
        try
        {
            return await _element.EvaluateAsync<string?>(NameScript) ?? _name;
        }
        catch (PlaywrightException)
        {
            // Its document went with the gesture, or its whole page did as it opened another.
            return _name;
        }
    }

    public Task<string> AroundAsync() => Surroundings.OfAsync(_element);

    private static async Task<IElementHandle?> HandleAsync(IFrame frame, double x, double y) =>
        (await frame.EvaluateHandleAsync(AtScript, new[] { x, y })).AsElement();
}