using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// A page as whoever works on it has it. Playwright gives a question no timeout, whatever the script, and a page
// whose script holds its thread answers none: page.content() kept one browse waiting for 35 minutes. Asked
// here, a question ends in an answer or in the page being unresponsive.
//   BoundedPage.cs   the page: its content, its size, and what is not a question
//   BoundedFrame.cs  one document of it, an element in one, and what stands for an answer nobody could give
public sealed class BoundedPage(IPage page, TimeProvider time)
{
    // These answer in milliseconds whenever the page is alive, so a bound tells a hung page from a slow one.
    // Generous on purpose: too short fails a busy page that would have answered, too long only makes a dead one
    // wait.
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    // For what is no question and ends by a timeout of its own: a navigation, a gesture on an element, an event.
    // A question put to it, or to anything it hands out, and its mouse or keyboard, fail BoundedPageConformanceTests.
    public IPage Playwright { get; } = page;

    public TimeProvider Time { get; } = time;

    public string Url => Playwright.Url;

    // The page's own document.
    public BoundedFrame Main => new(this, Playwright.MainFrame);

    // Every other one it shows now, however deep.
    public IReadOnlyList<BoundedFrame> Frames =>
    [
        .. Playwright.Frames
            .Where(frame => !ReferenceEquals(frame, Playwright.MainFrame) && !frame.IsDetached)
            .Select(frame => new BoundedFrame(this, frame))
    ];

    public Task<T> EvaluateAsync<T>(string script, object? argument = null) => Main.EvaluateAsync<T>(script, argument);

    // For a script that answers nothing.
    public Task EvaluateAsync(string script, object? argument = null) => EvaluateAsync<object?>(script, argument);

    // The page's own thread takes what they send, and has no timeout to take it in either. One bound for the whole
    // of a gesture: a longer one than any is held or dragged for.
    public Task MouseAsync(Func<IMouse, Task> gesture) => Main.AnsweredAsync(gesture(Playwright.Mouse));

    public Task KeyboardAsync(Func<IKeyboard, Task> gesture) => Main.AnsweredAsync(gesture(Playwright.Keyboard));

    public Task<string> ContentAsync() => ReadAsync(() => Playwright.ContentAsync());

    // What a script reads of whichever document stands there, or follows.
    public Task<string> ReadAsync(string script, object? argument = null) =>
        ReadAsync(() => Playwright.MainFrame.EvaluateAsync<string>(script, argument));

    // A page between two documents (one that sent itself on as it loaded) refuses the read rather than
    // answering it; the read is then made of the document that follows, inside the same bound.
    private async Task<string> ReadAsync(Func<Task<string>> readAsync)
    {
        var began = Time.GetTimestamp();
        while (true)
        {
            try
            {
                return await Main.AnsweredAsync(readAsync(), left());
            }
            catch (PlaywrightException ex) when (IsNavigating(ex) && left() > TimeSpan.Zero)
            {
                await NextDocumentAsync(left());
                if (left() <= TimeSpan.Zero)
                {
                    throw;
                }
            }
        }

        TimeSpan left() => Deadline - Time.GetElapsedTime(began);
    }

    // Playwright's own words for a read, and for a script, that met a navigation: it asks once and does not try again.
    private static bool IsNavigating(PlaywrightException ex) =>
        ex.Message.Contains("page is navigating", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("because of a navigation", StringComparison.OrdinalIgnoreCase);

    private async Task NextDocumentAsync(TimeSpan within)
    {
        try
        {
            await Playwright.WaitForLoadStateAsync(
                LoadState.DOMContentLoaded, new PageWaitForLoadStateOptions { Timeout = (float)within.TotalMilliseconds });
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
            // The read that follows says what became of the page.
        }
    }

    // For a navigation that never committed: the page may have held its thread before the browser could
    // say it had, on a tab still at about:blank. A tab only waiting for its site answers at once, if
    // sometimes only to refuse, and one that does not is hung, and throws as any read of it would.
    public async Task EnsureAnsweringAsync()
    {
        try
        {
            await ContentAsync();
        }
        catch (PlaywrightException)
        {
            // It answered.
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
    public async Task<bool> ResizeAsync(int width, int height)
    {
        var resize = Playwright.SetViewportSizeAsync(width, height);
        using var over = new CancellationTokenSource();
        var sized = SizedAsync(width, height, over.Token);
        try
        {
            await await Task.WhenAny(resize, sized).WaitAsync(ResizeDeadline, Time);
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or PlaywrightException)
        {
            return false;
        }
        finally
        {
            await over.CancelAsync();
            // Whatever becomes of either later, nobody is waiting on it now.
            BoundedFrame.Abandon(resize);
            BoundedFrame.Abandon(sized);
        }
    }

    private async Task SizedAsync(int width, int height, CancellationToken ct)
    {
        do
        {
            await Task.Delay(_sizeLook, Time, ct);
        } while (await EvaluateAsync<int[]?>("() => [innerWidth, innerHeight]").IfBetweenDocumentsAsync(null)
                     is not [var w, var h] || w != width || h != height);
    }
}

// Thrown out of a tab's work when its page stopped answering. The tab protocol closes that tab,
// which ends the calls still pending on it, and answers TabOutcome.Unresponsive.
internal sealed class PageUnresponsiveException(string url)
    : Exception($"The page at {url} stopped responding.")
{
    public string Url { get; } = url;
}