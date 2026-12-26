using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// One document of a page: its own, or a frame's. The page's own not answering is the page not answering. A frame's
// is only that frame's: its bound is shorter and ends in a TimeoutException, which whoever asked passes over
// (IfBetweenDocumentsAsync), since the page around it still answers.
public sealed class BoundedFrame
{
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    private readonly BoundedPage _page;
    private readonly IFrame _frame;

    internal BoundedFrame(BoundedPage page, IFrame frame) => (_page, _frame) = (page, frame);

    public bool IsMain => ReferenceEquals(_frame, _page.Playwright.MainFrame);

    // The document this one is shown in; null for the page's own.
    public BoundedFrame? Parent => _frame.ParentFrame is { } parent ? new BoundedFrame(_page, parent) : null;

    // For a gesture on the element, which has a timeout of its own.
    public ILocator Locator(string selector) => _frame.Locator(selector);

    public Task<T> EvaluateAsync<T>(string script, object? argument = null, TimeSpan? within = null) =>
        AnsweredAsync(_frame.EvaluateAsync<T>(script, argument), within);

    public async Task<bool> HoldsAsync(string selector) => await AnsweredAsync(Locator(selector).CountAsync()) > 0;

    // Of what a locator of this document names as it stands: neither waits for it to be there.
    public Task<bool> IsVisibleAsync(ILocator locator) => AnsweredAsync(locator.IsVisibleAsync());

    public Task<T> EvaluateAllAsync<T>(ILocator locator, string script, object? argument = null) =>
        AnsweredAsync(locator.EvaluateAllAsync<T>(script, argument));

    public Task<LocatorBoundingBoxResult?> BoxAsync(ILocator locator) => AnsweredAsync(locator.BoundingBoxAsync());

    // The element a script answers with; null where it answers none.
    public async Task<BoundedElement?> ElementAsync(string script, object? argument = null) =>
        (await AnsweredAsync(_frame.EvaluateHandleAsync(script, argument))).AsElement() is { } element
            ? new BoundedElement(this, element)
            : null;

    // The document shown in the frame a selector names; null where that is no frame.
    public async Task<BoundedFrame?> FrameAtAsync(string selector, TimeSpan within)
    {
        var element = await Locator(selector).ElementHandleAsync(new() { Timeout = (float)within.TotalMilliseconds });
        return await new BoundedElement(this, element).FrameAsync();
    }

    // The element that shows this document, in the one around it: a frame's alone has one.
    public async Task<BoundedElement> OwnerAsync() =>
        new(Parent!, await Parent!.AnsweredAsync(_frame.FrameElementAsync()));

    internal BoundedFrame Shown(IFrame frame) => new(_page, frame);

    internal async Task<T> AnsweredAsync<T>(Task<T> asked, TimeSpan? within = null)
    {
        try
        {
            return await asked.WaitAsync(within ?? (IsMain ? BoundedPage.Deadline : Deadline), _page.Time);
        }
        // The bound's own end, and not one the question came to by itself.
        catch (TimeoutException) when (!asked.IsCompleted)
        {
            Abandon(asked);
            throw IsMain
                ? new PageUnresponsiveException(_page.Url)
                : new TimeoutException($"A frame of the page at {_page.Url} did not answer.");
        }
    }

    internal Task AnsweredAsync(Task asked)
    {
        return AnsweredAsync(doneAsync());

        async Task<bool> doneAsync()
        {
            await asked;
            return true;
        }
    }

    // Closing its page faults what nobody is waiting on now.
    internal static void Abandon(Task asked) =>
        _ = asked.ContinueWith(t => _ = t.Exception,
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
}

// An element held as itself, so it can be asked again whatever the page has numbered or drawn since.
public sealed class BoundedElement
{
    private readonly IElementHandle _element;

    internal BoundedElement(BoundedFrame document, IElementHandle element) => (Document, _element) = (document, element);

    // The document it is in, whose bound its answers have.
    public BoundedFrame Document { get; }

    public Task<T> EvaluateAsync<T>(string script) => Document.AnsweredAsync(_element.EvaluateAsync<T>(script));

    public Task<ElementHandleBoundingBoxResult?> BoxAsync() => Document.AnsweredAsync(_element.BoundingBoxAsync());

    // The document it shows, where it is a frame.
    public async Task<BoundedFrame?> FrameAsync() =>
        await Document.AnsweredAsync(_element.ContentFrameAsync()) is { } shown ? Document.Shown(shown) : null;
}

internal static class PageAnswers
{
    // `instead` where there was no document to answer. One between two (it sent itself on, or is being drawn anew)
    // refuses the question rather than answering it, and a frame's that holds its thread is passed over the same
    // way. A page that stopped answering, or one that is closed, is neither.
    public static async Task<T> IfBetweenDocumentsAsync<T>(this Task<T> asked, T instead)
    {
        try
        {
            return await asked;
        }
        catch (Exception ex) when (ex is TimeoutException
                                   || (ex is PlaywrightException && !BrowserSessionManager.IsConnectionClosed(ex)))
        {
            return instead;
        }
    }
}