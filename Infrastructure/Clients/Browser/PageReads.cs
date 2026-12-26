using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// Reads of a page that answer in milliseconds whenever the page is alive, so a bound on them
// tells a hung page from a slow one. page.content() has no timeout of its own, and a page whose
// script holds its thread kept one browse waiting on it for 35 minutes.
internal static class PageReads
{
    // Generous on purpose: too short fails a busy page that would have answered, too long only
    // makes a dead one wait.
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    // A page between two documents (one that sent itself on as it loaded) refuses the read rather than
    // answering it; the read is then made of the document that follows, inside the same bound.
    public static async Task<string> ContentAsync(IPage page, TimeProvider time)
    {
        var began = time.GetTimestamp();
        while (true)
        {
            try
            {
                return await AnsweredAsync(page, page.ContentAsync(), time, Deadline - time.GetElapsedTime(began));
            }
            catch (PlaywrightException ex) when (IsBetweenDocuments(ex) && time.GetElapsedTime(began) < Deadline)
            {
                await NextDocumentAsync(page, Deadline - time.GetElapsedTime(began));
            }
        }
    }

    // An evaluate has no timeout of its own either, whatever the script.
    public static Task<T> EvaluateAsync<T>(IPage page, string script, object? argument, TimeProvider time) =>
        AnsweredAsync(page, page.EvaluateAsync<T>(script, argument), time);

    // Whatever was asked of the page or of a frame in it: its answer, or that the page is unresponsive.
    public static Task<T> AnsweredAsync<T>(IPage page, Task<T> asked, TimeProvider time) =>
        AnsweredAsync(page, asked, time, Deadline);

    private static async Task<T> AnsweredAsync<T>(IPage page, Task<T> asked, TimeProvider time, TimeSpan within)
    {
        var answered = asked.WaitAsync(within, time);
        try
        {
            return await answered;
        }
        // The bound's own end, and not one the question came to by itself.
        catch (System.TimeoutException) when (!asked.IsCompleted)
        {
            Abandon(asked);
            throw new PageUnresponsiveException(page.Url);
        }
    }

    // The tab protocol closes the page, which faults what nobody is waiting on now.
    private static void Abandon(Task asked) =>
        _ = asked.ContinueWith(t => _ = t.Exception,
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    // Playwright's own words for a read that met a navigation: it makes the read once and does not try again.
    private static bool IsBetweenDocuments(PlaywrightException ex) =>
        ex.Message.Contains("page is navigating", StringComparison.OrdinalIgnoreCase);

    private static async Task NextDocumentAsync(IPage page, TimeSpan within)
    {
        try
        {
            await page.WaitForLoadStateAsync(
                LoadState.DOMContentLoaded, new PageWaitForLoadStateOptions { Timeout = (float)within.TotalMilliseconds });
        }
        catch (Exception ex) when (ex is PlaywrightException or System.TimeoutException)
        {
            // The read that follows says what became of the page.
        }
    }

    // A resize is answered at once by a page that is alive, but Firefox answers only when its window
    // has resized and gives the call no bound: one never answered held its caller until the process was
    // killed. Short beside the reads' bound, as nothing is lost by a view left at the size it has.
    public static readonly TimeSpan ResizeDeadline = TimeSpan.FromSeconds(15);

    // Now and then the page takes its size and only the answer is lost, so the page is asked as well:
    // waiting the bound out held a person's view still all that while.
    private static readonly TimeSpan _sizeLook = TimeSpan.FromMilliseconds(250);

    // False when the page neither answered nor took the size in time, or closed under the resize.
    public static async Task<bool> ResizeAsync(IPage page, int width, int height, TimeProvider time)
    {
        var resize = page.SetViewportSizeAsync(width, height);
        using var over = new CancellationTokenSource();
        try
        {
            await await Task.WhenAny(resize, SizedAsync(page, width, height, time, over.Token))
                .WaitAsync(ResizeDeadline, time);
            return true;
        }
        catch (Exception ex) when (ex is System.TimeoutException or PlaywrightException)
        {
            return false;
        }
        finally
        {
            await over.CancelAsync();
            // Whatever becomes of it later, nobody is waiting on it now.
            Abandon(resize);
        }
    }

    private static async Task SizedAsync(IPage page, int width, int height, TimeProvider time, CancellationToken ct)
    {
        do
        {
            await Task.Delay(_sizeLook, time, ct);
        } while (!await HasSizeAsync(page, width, height));
    }

    private static async Task<bool> HasSizeAsync(IPage page, int width, int height)
    {
        try
        {
            return await page.EvaluateAsync<int[]>("() => [innerWidth, innerHeight]") is [var w, var h]
                   && w == width && h == height;
        }
        catch (PlaywrightException)
        {
            // Between two documents, or closed, which the resize itself says.
            return false;
        }
    }

    // For a navigation that never committed: the page may have held its thread before the browser could
    // say it had, on a tab still at about:blank. A tab only waiting for its site answers at once, if
    // sometimes only to refuse, and one that does not is hung, and throws as any read of it would.
    public static async Task EnsureAnsweringAsync(IPage page, TimeProvider time)
    {
        try
        {
            await ContentAsync(page, time);
        }
        catch (PlaywrightException)
        {
            // It answered.
        }
    }
}

// Thrown out of a tab's work when its page stopped answering. The tab protocol closes that tab,
// which ends the calls still pending on it, and answers TabOutcome.Unresponsive.
internal sealed class PageUnresponsiveException(string url)
    : Exception($"The page at {url} stopped responding.")
{
    public string Url { get; } = url;
}