using System.Globalization;
using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// What a gesture's value may be, and what is said of one that is not it.
internal static class GestureValues
{
    public static bool IsNotAKey(PlaywrightException ex) =>
        ex.Message.Contains("Unknown key", StringComparison.OrdinalIgnoreCase);

    public static WebActionResult NotAKey(WebActionRequest request, BoundedPage page) => new(
        request.SessionId, WebActionStatus.InvalidRequest, page.Url, false, null,
        $"'{request.Value}' is not a key. Keys are named as the keyboard names them: Enter, Escape, "
        + "Tab, ArrowDown, PageDown, a single character, or a chord such as Control+a.");

    private const double DefaultHoldSeconds = 3;
    private const double MaxHoldSeconds = 30;

    public static float? HoldMs(string? seconds) =>
        string.IsNullOrWhiteSpace(seconds) ? (float)(DefaultHoldSeconds * 1000)
        : double.TryParse(seconds, NumberStyles.Float, CultureInfo.InvariantCulture, out var held)
          && held is > 0 and <= MaxHoldSeconds ? (float)(held * 1000)
        : null;

    public static WebActionResult NotAHold(WebActionRequest request, BoundedPage page) => new(
        request.SessionId, WebActionStatus.InvalidRequest, page.Url, false, null,
        $"'{request.Value}' is not a time to hold: value is the seconds, up to {MaxHoldSeconds:0}.");

    public static WebActionResult Unscrollable(WebActionRequest request, BoundedPage page) => new(
        request.SessionId, WebActionStatus.InvalidRequest, page.Url, false, null,
        $"'{request.Value}' is not a way to scroll: down, up, top or bottom.");
}