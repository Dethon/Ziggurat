using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// What a gesture asked for, watched from before it: what the page's script asks, whose answer is what sends a page
// on or redraws it (a "pay" that asks first and leaves after), and a window, which is no popup until it answers.
internal sealed class GestureWatch : IDisposable
{
    private readonly IPage _page;
    private readonly IBrowserContext _context;
    private readonly Lock _lock = new();
    private readonly HashSet<IRequest> _asked = [];

    // Asked and already answered is still asked: what the answer draws is waited for.
    private readonly TaskCompletionSource _everAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _windowAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _answered = Settled();
    private IRequest? _window;
    private TaskCompletionSource? _windowDropped;

    public GestureWatch(IPage page, IBrowserContext context)
    {
        _page = page;
        _context = context;
        _page.Request += OnRequest;
        _page.RequestFinished += OnRequestDone;
        _page.RequestFailed += OnRequestDone;
        _context.Request += OnContextRequest;
        _context.RequestFailed += OnContextRequestFailed;
    }

    // Done once the page's script has asked for anything since the watch began.
    public Task Asked => _everAsked.Task;

    // Done once the gesture has asked for a window, whose first page is then a wait of its own.
    public Task WindowAsked => _windowAsked.Task;

    // Null where the gesture asked for no window; else done once the browser gives up its address, which a refused
    // one and one answered with nothing to show come to.
    public Task? WindowDropped
    {
        get
        {
            lock (_lock)
            {
                return _windowDropped?.Task;
            }
        }
    }

    // Until everything asked since the watch began is answered, or the grace is up: a request that stays open
    // (a stream, a long poll) is a page's own business and is not waited out.
    public async Task<bool> RequestsAnsweredAsync(TimeSpan grace, TimeProvider time, CancellationToken ct)
    {
        Task answered;
        lock (_lock)
        {
            if (!Asked.IsCompleted)
            {
                return false;
            }

            answered = _answered.Task;
        }

        try
        {
            await answered.WaitAsync(grace, time, ct);
        }
        catch (TimeoutException)
        {
            // Read as it stands.
        }

        return true;
    }

    public void Dispose()
    {
        _page.Request -= OnRequest;
        _page.RequestFinished -= OnRequestDone;
        _page.RequestFailed -= OnRequestDone;
        _context.Request -= OnContextRequest;
        _context.RequestFailed -= OnContextRequestFailed;
    }

    // A script's own requests only: a picture or a stylesheet the gesture revealed changes nothing to wait for.
    private void OnRequest(object? sender, IRequest request)
    {
        if (request.ResourceType is not ("xhr" or "fetch"))
        {
            return;
        }

        lock (_lock)
        {
            if (_asked.Count == 0)
            {
                _answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            _asked.Add(request);
            _everAsked.TrySetResult();
        }
    }

    private void OnRequestDone(object? sender, IRequest request)
    {
        lock (_lock)
        {
            if (_asked.Remove(request) && _asked.Count == 0)
            {
                _answered.TrySetResult();
            }
        }
    }

    // The request of a page the browser has not told of, sent from the site acted on. A link that names no referrer
    // cannot be told from another tab's, and is left to the popup's grace. A redirect is a request of its own.
    private void OnContextRequest(object? sender, IRequest request)
    {
        if (!request.IsNavigationRequest || HasPage(request)
            || SiteOf(request.Headers.GetValueOrDefault("referer")) is not { } site
            || !_page.Frames.Any(frame => SiteOf(frame.Url) == site))
        {
            return;
        }

        lock (_lock)
        {
            _window = request;
            if (_windowDropped is null or { Task.IsCompleted: true })
            {
                _windowDropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            _windowAsked.TrySetResult();
        }
    }

    private void OnContextRequestFailed(object? sender, IRequest request)
    {
        lock (_lock)
        {
            if (ReferenceEquals(request, _window))
            {
                _windowDropped?.TrySetResult();
            }
        }
    }

    // Playwright throws for the frame of a page it has not made yet.
    private static bool HasPage(IRequest request)
    {
        try
        {
            return request.Frame is not null;
        }
        catch (PlaywrightException)
        {
            return false;
        }
    }

    private static string? SiteOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Authority) : null;

    private static TaskCompletionSource Settled()
    {
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        settled.SetResult();
        return settled;
    }
}