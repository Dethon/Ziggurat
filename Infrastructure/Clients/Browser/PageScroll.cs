using System.Text.Json;

namespace Infrastructure.Clients.Browser;

// Turning the page, or a pane of it, a screen at a time.
internal static class PageScroll
{
    // A screen less a little, so the last lines of one are the first of the next.
    private const double ScreenShare = 0.85;
    public const int PaneWheelPx = 600;

    public static int? WheelTurn(string? direction) => direction?.Trim().ToLowerInvariant() switch
    {
        null or "" or "down" => 1,
        "up" => -1,
        _ => null
    };

    // Where the page stands after the scroll, or null for a direction that is none. A page whose body does
    // not scroll (an app that scrolls a pane of its own) is turned by the wheel, over its middle.
    private const string PageScript =
        """
        ([direction, share]) => {
            const root = document.scrollingElement || document.documentElement;
            const before = root.scrollTop;
            const screen = Math.round(innerHeight * share);
            const top = { down: before + screen, up: before - screen, top: 0, bottom: root.scrollHeight }[direction];
            if (top === undefined) return null;
            root.scrollTo({ top, behavior: 'instant' });
            return { moved: root.scrollTop !== before, at: Math.round(root.scrollTop),
                     end: Math.max(0, root.scrollHeight - innerHeight), width: innerWidth, height: innerHeight };
        }
        """;

    public static async Task<string?> PageAsync(BoundedPage page, string? direction)
    {
        var asked = string.IsNullOrWhiteSpace(direction) ? "down" : direction.Trim().ToLowerInvariant();
        var stands = await page.EvaluateAsync<JsonElement?>(PageScript, new object[] { asked, ScreenShare });
        if (stands is not { ValueKind: JsonValueKind.Object } read)
        {
            return null;
        }

        var (at, end) = (read.GetProperty("at").GetInt32(), read.GetProperty("end").GetInt32());
        if (!read.GetProperty("moved").GetBoolean() && end == 0 && WheelTurn(asked) is { } turn)
        {
            var (width, height) = (read.GetProperty("width").GetInt32(), read.GetProperty("height").GetInt32());
            await page.MouseAsync(async mouse =>
            {
                await mouse.MoveAsync(width / 2f, height / 2f);
                await mouse.WheelAsync(0, (float)(turn * height * ScreenShare));
            });
            return "The page itself does not scroll; the wheel was turned over its middle.";
        }

        return (at, end) switch
        {
            (_, 0) => "The page is one screen: there is nothing to scroll to.",
            ( <= 0, _) => $"Scrolled to the top of {end} px.",
            _ when at >= end - 1 => $"Scrolled to the bottom ({end} px).",
            _ => $"Scrolled to {at} of {end} px."
        };
    }
}