using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// Whether the page has sent itself somewhere it has not arrived yet. A bot check's script submits
// a form or replaces the location once it has run, and until the server answers, the page still
// shows the check: reading it then extracts "One moment." as the content, and a script evaluated
// as the new document commits throws instead. Started before the browse's own navigation, because
// an inline script can send the page on before the goto returns; that navigation's own commit
// clears it like any other.
internal sealed class MainFrameNavigationWatch : IDisposable
{
    private readonly BoundedPage _page;
    private readonly Lock _lock = new();
    private IRequest? _pending;
    private bool _expecting;
    private bool _endedInAFile;
    private int _commits;
    private TaskCompletionSource _arrived = NewSignal();

    public MainFrameNavigationWatch(BoundedPage page)
    {
        _page = page;
        _page.Playwright.Request += OnRequest;
        _page.Playwright.RequestFailed += OnRequestFailed;
        _page.Playwright.FrameNavigated += OnFrameNavigated;
        _page.Playwright.Download += OnDownload;
    }

    public bool InFlight
    {
        get
        {
            lock (_lock)
            {
                return _pending is not null || _expecting;
            }
        }
    }

    // More than the one arrival a load was asked for: the page has sent itself on since, whether or not it was seen
    // to leave. A move within a document is counted too.
    public bool ArrivedAgain
    {
        get
        {
            lock (_lock)
            {
                return _commits > 1;
            }
        }
    }

    // Answers once the navigation in flight commits or fails, or at the deadline: a follow-up the
    // server never answers is read as what is on screen rather than holding the browse to its cap.
    // False at the deadline: the flight is still on, and waiting for it again waits as long again.
    public async Task<bool> WaitAsync(TimeSpan deadline, CancellationToken ct)
    {
        Task arrived;
        lock (_lock)
        {
            if (_pending is null && !_expecting)
            {
                return true;
            }

            arrived = _arrived.Task;
        }

        var first = await Task.WhenAny(arrived, Task.Delay(deadline, _page.Time, ct));
        ct.ThrowIfCancellationRequested();
        return ReferenceEquals(first, arrived);
    }

    // Marks a document once its own script starts a navigation to another: the Navigation API's navigate
    // event, else beforeunload. In every page of a context, ahead of its own scripts; the next document starts
    // unmarked.
    public const string LeavingMark = """
        (() => {
          const mark = () => { document.__zigguratLeaving = true; };
          if (window.navigation) {
            window.navigation.addEventListener('navigate', e => { if (!e.destination.sameDocument) mark(); });
          } else {
            window.addEventListener('beforeunload', mark);
          }
        })();
        """;

    // For a script that starts a watch over a page: what it said of leaving before is not waited on.
    public const string Unsaid = "document.__zigguratLeaving = false;";

    // A request seen, or a page saying it is leaving before its request was, which is then waited out to the next
    // commit. A page that cannot be asked is left to the requests.
    public async Task<bool> IsLeavingAsync()
    {
        int commits;
        bool endedInAFile;
        lock (_lock)
        {
            if (_pending is not null || _expecting)
            {
                return true;
            }

            (commits, endedInAFile) = (_commits, _endedInAFile);
        }

        try
        {
            if (endedInAFile)
            {
                // No document follows a file handed over: the one on screen, which said it was leaving, stays.
                await UnsayLeavingAsync();
                return false;
            }

            if (!await _page.EvaluateAsync<bool>("() => !!document.__zigguratLeaving"))
            {
                return false;
            }
        }
        catch (PlaywrightException)
        {
            return false;
        }

        // A page that said so and has gone since, before its answer was read, is there already.
        lock (_lock)
        {
            if (_commits == commits)
            {
                Expect();
            }
        }

        return true;
    }

    // The document said it was leaving and did not (its navigation ended in a file, was never answered, or
    // was started and dropped by the page): unsaid, or every later call waits on it. Between two documents there
    // is nothing to unsay: the next one starts unmarked.
    public Task UnsayLeavingAsync() =>
        _page.EvaluateAsync<object?>($"() => {{ {Unsaid} }}").IfBetweenDocumentsAsync(null);

    // The page says it is leaving before any request has been seen: Firefox stops parsing a page whose script
    // navigates and asks for the next document only later, and in between the page is complete with nothing in
    // flight. Until the next main-frame commit, or a failure of the request it makes, the flight is on.
    private void Expect()
    {
        if (_arrived.Task.IsCompleted)
        {
            _arrived = NewSignal();
        }

        _expecting = true;
    }

    public void Dispose()
    {
        _page.Playwright.Request -= OnRequest;
        _page.Playwright.RequestFailed -= OnRequestFailed;
        _page.Playwright.FrameNavigated -= OnFrameNavigated;
        _page.Playwright.Download -= OnDownload;
    }

    private void OnRequest(object? sender, IRequest request)
    {
        if (!request.IsNavigationRequest || request.Frame.ParentFrame is not null)
        {
            return;
        }

        lock (_lock)
        {
            if (_arrived.Task.IsCompleted)
            {
                _arrived = NewSignal();
            }

            _endedInAFile = false;
            _pending = request;
        }
    }

    // A download is its navigation's end: the request neither fails nor commits, and waiting for either cost
    // a click on an export link three minutes.
    private void OnDownload(object? sender, IDownload download)
    {
        lock (_lock)
        {
            _endedInAFile = true;
            Arrive();
        }
    }

    private void OnRequestFailed(object? sender, IRequest request)
    {
        lock (_lock)
        {
            if (ReferenceEquals(request, _pending))
            {
                Arrive();
            }
        }
    }

    // Only the requested document's commit ends the flight. Firefox reports a request from its parent
    // process and a commit from the page's own, so under load the commit of the document already on
    // screen can arrive after the request its script made next; taken as the arrival, it cleared a
    // follow-up still in flight and the browse read the bot check itself. A redirect is a request of
    // its own for each hop, so the pending one is always the address the page commits.
    private void OnFrameNavigated(object? sender, IFrame frame)
    {
        if (frame.ParentFrame is not null)
        {
            return;
        }

        lock (_lock)
        {
            _commits++;
            if (_pending is null ? _expecting : SameDocument(_pending.Url, frame.Url))
            {
                Arrive();
            }
        }
    }

    private static bool SameDocument(string requested, string committed) =>
        string.Equals(
            Landing.WithoutFragment(requested), Landing.WithoutFragment(committed), StringComparison.Ordinal);

    private void Arrive()
    {
        _pending = null;
        _expecting = false;
        _arrived.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}