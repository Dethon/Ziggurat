using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// A point of the screenshot, where no ref names what is there.
internal static class ScreenPoints
{
    public static bool IsOnScreen(BoundedPage page, PagePoint point) =>
        point is { X: >= 0, Y: >= 0 }
        && (page.Playwright.ViewportSize is not { } screen || (point.X < screen.Width && point.Y < screen.Height));

    public static async Task<bool> IsShownOnScreenAsync(BoundedPage page, AccessibilitySnapshotService.RefTarget target) =>
        await target.Frame.BoxAsync(target.Locator) is { } box
        && IsOnScreen(page, new PagePoint((int)(box.X + box.Width / 2), (int)(box.Y + box.Height / 2)));

    private const int DragMoves = 20;

    // At rest before letting go, or a map takes the speed it was let go at and flies on. Let go whatever happens:
    // a button left down makes a drag of every later move.
    public static async Task DragFromHereAsync(BoundedPage page, PagePoint end)
    {
        await page.Playwright.Mouse.DownAsync();
        try
        {
            await page.Playwright.Mouse.MoveAsync(end.X, end.Y, new() { Steps = DragMoves });
            await Task.Delay(150);
        }
        finally
        {
            await page.Playwright.Mouse.UpAsync();
        }
    }

    public static WebActionResult OffTheScreen(WebActionRequest request, BoundedPage page, PagePoint point) => new(
        request.SessionId, WebActionStatus.InvalidRequest, page.Url, false, null,
        $"{point.X},{point.Y} is not on the screen, which is {page.Playwright.ViewportSize?.Width} by "
        + $"{page.Playwright.ViewportSize?.Height}: a point is counted in the screenshot's pixels from its top left.");
}