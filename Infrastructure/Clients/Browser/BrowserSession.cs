using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// One conversation's tab pool, its current tab, and the registry routing each ref to the tab that stamped it.
public class BrowserSession(string sessionId, DateTimeOffset createdAt)
{
    // Oldest fall off first; a ref whose entry fell off routes as unknown.
    private const int MaxRanges = 128;

    // Url as the model asked (the spelling a recovery names), LandedUrl as the page reported it at stamp time
    // (a redirect respells the same page). A tab has moved past the ref only if it sits where neither names.
    private sealed record RefRange(
        RefNamespace Ns, int Start, int End, BrowserTab Tab, string Url, string LandedUrl)
    {
        public RefRangeState State { get; set; } = RefRangeState.Active;

        public bool StillOn(string url) =>
            string.Equals(url, Url, StringComparison.Ordinal)
            || string.Equals(url, LandedUrl, StringComparison.Ordinal);
    }

    private readonly List<RefRange> _ranges = [];

    public string SessionId { get; } = sessionId;
    public DateTimeOffset CreatedAt { get; } = createdAt;
    public DateTimeOffset LastAccessedAt { get; internal set; } = createdAt;
    internal BrowserTab? CurrentTab { get; set; }
    internal SessionRefCounters Counters { get; } = new();

    // A sequence, not a clock: a WSL2 host steps its wall clock backwards, and the pool evicted the tab just used.
    private long _touchSequence;

    private readonly Lock _touchGate = new();

    internal long TouchCurrent(BrowserTab tab, bool adopted = false)
    {
        lock (_touchGate)
        {
            tab.LastTouch = ++_touchSequence;
            if (adopted)
            {
                tab.AdoptedAt = tab.LastTouch;
            }

            CurrentTab = tab;
            return tab.LastTouch;
        }
    }

    // A popup adopted while the call worked is what the site just did: the call's tail refreshes its own tab's
    // LRU place without taking current back.
    internal void TouchAfterWork(BrowserTab tab, long startedAt)
    {
        lock (_touchGate)
        {
            tab.LastTouch = ++_touchSequence;
            // A popup that closed itself (a login window done) keeps nothing.
            if (CurrentTab is { AdoptedAt: { } adopted, Page.IsClosed: false } popup
                && !ReferenceEquals(popup, tab)
                && adopted > startedAt)
            {
                return;
            }

            CurrentTab = tab;
        }
    }

    // This session's pool mutation (create, reuse, evict, adopt), and nothing else's.
    internal SemaphoreSlim PoolGate { get; } = new(1, 1);

    // Mutated under PoolGate but read by routing and teardown on other threads, so every access takes
    // _ranges' monitor: the gate cannot make a List safe to read while it resizes.
    private readonly List<BrowserTab> _tabs = [];

    internal IReadOnlyList<BrowserTab> Tabs
    {
        get
        {
            lock (_ranges)
            {
                return [.. _tabs];
            }
        }
    }

    internal void AddTab(BrowserTab tab)
    {
        lock (_ranges)
        {
            _tabs.Add(tab);
        }
    }

    internal BrowserTab? FindByUrl(string url, IBrowserContext context)
    {
        lock (_ranges)
        {
            return _tabs.FirstOrDefault(t =>
                ReferenceEquals(t.Context, context) && (t.RequestedUrl == url || t.FinalUrl == url));
        }
    }

    // False for a tab the pool no longer holds: one evicted while the lending waited for it is about to close.
    internal bool TryLend(BrowserTab tab, string lending)
    {
        lock (_ranges)
        {
            if (tab.Lending is not null || !_tabs.Contains(tab))
            {
                return false;
            }

            tab.Lending = lending;
            return true;
        }
    }

    internal void DropClosedTabs()
    {
        lock (_ranges)
        {
            foreach (var dead in _tabs.Where(t => t.Page.IsClosed).ToList())
            {
                _tabs.Remove(dead);
                CloseRangesOf(dead);
            }

            if (CurrentTab is { Page.IsClosed: true })
            {
                CurrentTab = _tabs.LastOrDefault();
            }
        }
    }

    internal BrowserTab? EvictLruIfAtCap(int cap)
    {
        lock (_ranges)
        {
            // A page in the person's hands is never closed under them: with every tab lent, the pool runs over.
            if (_tabs.Count < cap || _tabs.Where(t => t.Lending is null).MinBy(t => t.LastTouch) is not { } evicted)
            {
                return null;
            }

            _tabs.Remove(evicted);
            CloseRangesOf(evicted);
            return evicted;
        }
    }

    internal void RegisterRange(RefNamespace ns, int start, int end, BrowserTab tab, bool supersede = true)
    {
        lock (_ranges)
        {
            foreach (var range in _ranges.Where(r =>
                         supersede && r.Tab == tab && r.Ns == ns && r.State == RefRangeState.Active))
            {
                range.State = RefRangeState.Superseded;
            }

            _ranges.Add(new RefRange(ns, start, end, tab, tab.RequestedUrl, tab.FinalUrl));
            if (_ranges.Count > MaxRanges)
            {
                _ranges.RemoveAt(0);
            }
        }
    }

    internal void SupersedeRangesOf(BrowserTab tab)
    {
        lock (_ranges)
        {
            foreach (var range in _ranges.Where(r =>
                         r.Tab == tab && r.State == RefRangeState.Active))
            {
                range.State = RefRangeState.Superseded;
            }
        }
    }

    internal void SupersedeRangesOf(RefNamespace ns, BrowserTab tab)
    {
        lock (_ranges)
        {
            foreach (var range in _ranges.Where(r =>
                         r.Ns == ns && r.Tab == tab && r.State == RefRangeState.Active))
            {
                range.State = RefRangeState.Superseded;
            }
        }
    }

    internal void CloseRangesOf(BrowserTab tab)
    {
        lock (_ranges)
        {
            foreach (var range in _ranges.Where(r => r.Tab == tab))
            {
                range.State = RefRangeState.Closed;
            }
        }
    }

    internal RefRouting Route(RefNamespace ns, int number)
    {
        lock (_ranges)
        {
            // Newest first: it says what the number means today.
            var entry = Enumerable.Reverse(_ranges)
                .FirstOrDefault(r => r.Ns == ns && r.Start <= number && number <= r.End);

            return entry switch
            {
                null => new RefRouting.Unknown(),
                { State: RefRangeState.Active } when _tabs.Contains(entry.Tab) && !entry.Tab.Page.IsClosed
                    => new RefRouting.Routed(entry.Tab),
                { State: RefRangeState.Superseded } when _tabs.Contains(entry.Tab)
                    => new RefRouting.Superseded(entry.Url, CurrentUrlIfMoved(entry)),
                _ => new RefRouting.Closed(entry.Url, entry.Tab.Hung)
            };
        }
    }

    private static string? CurrentUrlIfMoved(RefRange entry)
    {
        if (entry.Tab.Page.IsClosed)
        {
            return null;
        }

        var current = entry.Tab.Page.Url;
        return entry.StillOn(current) ? null : current;
    }
}