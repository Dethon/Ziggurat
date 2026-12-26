using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// A point of the screenshot, where no ref names what is there.
internal static class ScreenPoints
{
    public static bool IsOnScreen(IPage page, PagePoint point) =>
        point is { X: >= 0, Y: >= 0 }
        && (page.ViewportSize is not { } screen || (point.X < screen.Width && point.Y < screen.Height));

    public static async Task<bool> IsShownOnScreenAsync(IPage page, ILocator locator) =>
        await locator.BoundingBoxAsync() is { } box
        && IsOnScreen(page, new PagePoint((int)(box.X + box.Width / 2), (int)(box.Y + box.Height / 2)));

    private const int DragMoves = 20;

    // At rest before letting go, or a map takes the speed it was let go at and flies on. Let go whatever happens:
    // a button left down makes a drag of every later move.
    public static async Task DragFromHereAsync(IPage page, PagePoint end)
    {
        await page.Mouse.DownAsync();
        try
        {
            await page.Mouse.MoveAsync(end.X, end.Y, new() { Steps = DragMoves });
            await Task.Delay(150);
        }
        finally
        {
            await page.Mouse.UpAsync();
        }
    }

    public static WebActionResult OffTheScreen(WebActionRequest request, IPage page, PagePoint point) => new(
        request.SessionId, WebActionStatus.InvalidRequest, page.Url, false, null,
        $"{point.X},{point.Y} is not on the screen, which is {page.ViewportSize?.Width} by {page.ViewportSize?.Height}: a "
        + "point is counted in the screenshot's pixels from its top left.");
}