using System.Collections.Concurrent;
using Domain.Tools.Web.Vfs;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// The tab-pool policy: which tab a browse lands on, dies at the cap or is current, and which numbers the
// stamping scripts may hand out. Kept apart from the browser so it is tested against faked pages.
//   BrowserSessionManager.cs           sessions: creation, idle pruning, teardown
//   BrowserSessionManager.Intents.cs   the tab protocol's intents (browse, current tab, by URL, by ref)
//   BrowserSessionManager.Action.cs    the by-ref action, and the popup that may answer it
//   BrowserSessionManager.Pipeline.cs  running a work under a held tab lock, within the deadline
//   BrowserSessionManager.Pool.cs      acquiring, adopting, evicting and locking tabs
//   BrowserSessionManager.Stamping.cs  the stamp lease and ref routing
// Beside it: BrowserSession, BrowserTab, BrowserSessionRefs (ranges and counters), TabOutcome, StampPolicy,
// TabWorkContext.
public partial class BrowserSessionManager : IAsyncDisposable
{
    public const int DefaultTabCap = 3;

    // The net under every work (web-browsing.md); a hung page is found far sooner by BoundedPage's own bound.
    public static readonly TimeSpan DefaultWorkDeadline = TimeSpan.FromMinutes(10);

    // Closing is a browser-level call that answers even for a page whose script holds its thread;
    // the bound is for a connection that has died under it.
    private static readonly TimeSpan _closeGrace = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, BrowserSession> _sessions = new();
    private readonly SemaphoreSlim _createLock = new(1, 1);
    private readonly TimeProvider _timeProvider;

    internal TimeProvider Time => _timeProvider;
    private readonly TimeSpan _idleTimeout;
    private readonly int _tabCap;
    private readonly TimeSpan _workDeadline;
    private readonly ITimer? _pruneTimer;
    private readonly PageFiles _files;

    internal PageFiles Files => _files;

    // How long a check that stands in a page's place is given to clear itself.
    internal TimeSpan WallPatience { get; }

    public BrowserSessionManager(
        TimeProvider? timeProvider = null,
        TimeSpan? idleTimeout = null,
        TimeSpan? pruneInterval = null,
        int tabCap = DefaultTabCap,
        TimeSpan? workDeadline = null,
        TimeSpan? wallPatience = null,
        WebFileAreas? files = null,
        TimeSpan? downloadLimit = null)
    {
        _files = new PageFiles(files, downloadLimit ?? PageFiles.DefaultDownloadLimit);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _idleTimeout = idleTimeout ?? TimeSpan.FromMinutes(30);
        _tabCap = Math.Max(1, tabCap);
        _workDeadline = workDeadline ?? DefaultWorkDeadline;
        WallPatience = wallPatience ?? BotWalls.Patience;

        if (pruneInterval is { } interval)
        {
            _pruneTimer = _timeProvider.CreateTimer(
                _ => _ = SafePruneAsync(),
                state: null,
                dueTime: interval,
                period: interval);
        }
    }

    private async Task SafePruneAsync()
    {
        try
        {
            await PruneIdleAsync();
        }
        catch
        {
            // A single failure must not kill the periodic timer.
        }
    }

    public async Task<BrowserSession> GetOrCreateAsync(string sessionId, CancellationToken ct = default)
    {
        if (_sessions.TryGetValue(sessionId, out var existing))
        {
            existing.LastAccessedAt = _timeProvider.GetUtcNow();
            return existing;
        }

        await _createLock.WaitAsync(ct);
        try
        {
            if (_sessions.TryGetValue(sessionId, out existing))
            {
                existing.LastAccessedAt = _timeProvider.GetUtcNow();
                return existing;
            }

            var session = new BrowserSession(sessionId, _timeProvider.GetUtcNow());
            _sessions[sessionId] = session;
            return session;
        }
        finally
        {
            _createLock.Release();
        }
    }

    public BrowserSession? Get(string sessionId)
    {
        return _sessions.GetValueOrDefault(sessionId);
    }

    public async Task CloseAsync(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out var session))
        {
            foreach (var tab in session.Tabs)
            {
                await CloseTabPageAsync(tab);
            }
        }
    }

    public void Remove(string sessionId)
    {
        // The connection dropped: closing its dead pages would throw. A fresh web_browse recreates them.
        _sessions.TryRemove(sessionId, out _);
    }

    public void Clear()
    {
        // As Remove: the connection died under every session.
        _sessions.Clear();
    }

    public async Task PruneIdleAsync()
    {
        var cutoff = _timeProvider.GetUtcNow() - _idleTimeout;
        var idleIds = _sessions
            .Where(kv => kv.Value.LastAccessedAt < cutoff && !kv.Value.Tabs.Any(tab => tab.Lending is not null))
            .Select(kv => kv.Key);

        await Task.WhenAll(idleIds.Select(CloseAsync));
    }

    private static async Task CloseTabPageAsync(BrowserTab tab)
    {
        if (!tab.Page.IsClosed)
        {
            try
            {
                await tab.Page.CloseAsync();
            }
            catch (PlaywrightException)
            {
                // Best-effort: a page whose connection died is already gone.
            }
        }
    }

    private async Task CloseAllAsync()
    {
        var sessions = _sessions.Values.ToList();
        _sessions.Clear();

        foreach (var tab in sessions.SelectMany(s => s.Tabs))
        {
            await CloseTabPageAsync(tab);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_pruneTimer is not null)
        {
            await _pruneTimer.DisposeAsync();
        }
        await CloseAllAsync();
        _createLock.Dispose();
        GC.SuppressFinalize(this);
    }
}