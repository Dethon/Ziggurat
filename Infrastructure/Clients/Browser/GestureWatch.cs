using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// What a gesture set going, watched from before it: the navigation it started, and the requests a page's
// script made for it, whose answer is what sends a page on or redraws it (a "pay" that asks first and
// leaves after). Nobody says beforehand that a click will navigate, so the action finds out here.
internal sealed class GestureWatch : IDisposable
{
    private readonly IPage _page;
    private readonly Lock _lock = new();
    private readonly HashSet<IRequest> _asked = [];

    // Asked and already answered is still asked: what the answer draws is waited for.
    private readonly TaskCompletionSource _everAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _answered = Settled();

    public GestureWatch(IPage page)
    {
        _page = page;
        Navigation = new MainFrameNavigationWatch(page);
        _page.Request += OnRequest;
        _page.RequestFinished += OnRequestDone;
        _page.RequestFailed += OnRequestDone;
    }

    public MainFrameNavigationWatch Navigation { get; }

    // Done once the page's script has asked for anything since the watch began.
    public Task Asked => _everAsked.Task;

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
        Navigation.Dispose();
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

    private static TaskCompletionSource Settled()
    {
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        settled.SetResult();
        return settled;
    }
}