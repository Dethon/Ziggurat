using Domain.Contracts;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// What the work sees. The lease never crosses: opened when the work asks, committed in the pipeline's tail,
// so a work cannot hold the counters wrong.
public sealed class TabWorkContext
{
    private readonly BrowserSessionManager _manager;
    private readonly BrowserSession _session;
    private readonly BrowserTab _tab;
    private readonly StampPolicy _stamping;
    private readonly CancellationToken _ct;
    private readonly Lock _leaseGate = new();
    private BrowserSessionManager.RefStampLease? _lease;
    private bool _abandoned;
    private int _stampedCount;
    private bool? _augment;

    internal TabWorkContext(
        BrowserSessionManager manager,
        BrowserSession session,
        BrowserTab tab,
        StampPolicy stamping,
        string urlBefore,
        long startedAt,
        CancellationToken ct)
    {
        _manager = manager;
        _session = session;
        _tab = tab;
        _stamping = stamping;
        UrlBefore = urlBefore;
        StartedAt = startedAt;
        _ct = ct;
    }

    // The touch the call began with; a popup adopted after it keeps current through the tail.
    internal long StartedAt { get; }

    // The raw Playwright page. Convention, not the type system, keeps it from escaping the lock.
    public IPage Page => _tab.Page;

    // Read under the lock: a navigation queued ahead of this call already moved the tab.
    public string UrlBefore { get; }

    // Where the last call left the tab, which is the address that call answered with: the page may have
    // sent itself on since.
    internal string LeftAt => _tab.FinalUrl;

    internal bool LeftByAction
    {
        get => _tab.LeftByAction;
        set => _tab.LeftByAction = value;
    }

    internal bool GivenBack
    {
        get => _tab.GivenBack;
        set => _tab.GivenBack = value;
    }

    // Whose cookies the tab carries, for life.
    internal IBrowserContext Context => _tab.Context;

    // Whether another document stands where the work began, when the work could tell: a form posted to its
    // own address replaces the document under one url, and a link within the page moves the url under one
    // document. Null falls back to the address, the only sign an unmarked page gives.
    internal bool? DocumentReplaced { get; set; }

    // The gesture started a navigation that had not answered when its wait ran out.
    internal bool NavigationStalled { get; set; }

    internal bool NewDocument => DocumentReplaced ?? BrowserSessionManager.SafeUrl(_tab.Page) != UrlBefore;

    // Augment (keep existing refs, number only what appeared) rather than restamp. Latched on first read, so
    // the capture and the lease's supersede flag answer "is this the document the refs were stamped on" the
    // same way.
    public bool AugmentRefs => _augment ??= _stamping is StampPolicy.Augmenting && !NewDocument;

    // The script answers how many refs it wrote; the count is committed after the work.
    public async Task StampAsync(Func<int, Task<int>> stamp)
    {
        if (_stamping.Namespace is not { } ns)
        {
            throw new InvalidOperationException("This intent's stamping policy is None.");
        }

        // A second ask would wait on the lock its first lease holds: refused rather than deadlocking the tab.
        if (_lease is not null)
        {
            throw new InvalidOperationException("This work already stamped; one stamp per run.");
        }

        var lease = await _manager.BeginStampAsync(_session.SessionId, ns, _tab, _ct);
        lock (_leaseGate)
        {
            if (_abandoned)
            {
                lease.Dispose();
                throw new InvalidOperationException("This work outran its deadline; its tab was closed.");
            }

            _lease = lease;
        }

        _stampedCount = await stamp(lease.Start);
    }

    // Yes to what this work's gesture makes the page ask, until the work ends.
    public void AcceptDialogs(string? promptText) => _tab.AcceptDialogs(promptText);

    // Every dialog since the last take, with its answer: told once, to the call that takes it.
    public IReadOnlyList<PageDialog> TakeDialogs() => _tab.TakeDialogs();

    // Every file the page handed over since the last take, once each is kept or given up on. `expecting`
    // is how long to wait for one known to be coming to be noted at all.
    public Task<IReadOnlyList<PageDownload>> TakeDownloadsAsync(TimeSpan expecting = default) =>
        _tab.TakeDownloadsAsync(expecting);

    // Ends the moment a popup is offered to this tab, or the act shows it did something else, so only a quiet
    // act pays the grace. True where a popup was offered.
    public async Task<bool> WaitForPopupAsync(TimeSpan grace, Task? somethingElse = null)
    {
        var offered = _tab.PopupOffered;
        try
        {
            await (somethingElse is null ? offered : Task.WhenAny(offered, somethingElse)).WaitAsync(grace, _manager.Time, _ct);
        }
        catch (TimeoutException)
        {
            // Nothing came of it.
        }

        return offered.IsCompletedSuccessfully;
    }

    internal void CommitLease()
    {
        if (_lease is null)
        {
            return;
        }

        _lease.Commit(_stampedCount, supersede: !AugmentRefs);
        _lease.Dispose();
        _lease = null;
    }

    // The work is over, however it went: its lease goes back, and its yes to the page's questions with it.
    internal void End()
    {
        _tab.StopAcceptingDialogs();
        lock (_leaseGate)
        {
            _lease?.Dispose();
            _lease = null;
        }
    }

    // The lease goes back now, and a later stamp is refused: nothing would be left to commit or release it.
    internal void Abandon()
    {
        lock (_leaseGate)
        {
            _abandoned = true;
            _lease?.Dispose();
            _lease = null;
        }
    }
}