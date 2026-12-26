using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// The tab protocol, one method per intent; the caller gets its work's result or a named wall. The ordering
// (acquire or route, lock, re-check under the lock, run, supersede, commit) lives here once.
public partial class BrowserSessionManager
{
    // Each retry is a fresh acquisition, which at the cap evicts a tab whose refs the model holds: past three,
    // the retryable wall beats joining the churn.
    public const int AcquireRetryBound = 3;

    // An existence check, not a wait (the element was in the agent's snapshot); long enough for a re-render.
    public const int RefResolutionTimeoutMs = 2_000;

    // Always supersedes the tab's refs: even a same-URL re-browse reloads the DOM.
    public async Task<TabOutcome<T>> BrowseAsync<T>(
        string sessionId,
        string url,
        IBrowserContext context,
        Func<TabWorkContext, Task<T>> work,
        CancellationToken ct = default)
    {
        foreach (var _ in Enumerable.Range(0, AcquireRetryBound))
        {
            var acquisition = await AcquireTabForBrowseAsync(sessionId, url, context, ct);
            var tabLock = await LockTabAsync(acquisition.Tab, ct);
            if (acquisition.Tab.Page.IsClosed)
            {
                // Evicted between acquisition and locking: the next acquisition drops it and opens a fresh one.
                tabLock.Dispose();
                continue;
            }

            using (tabLock)
            {
                acquisition.Tab.LeftByAction = false;
                acquisition.Tab.GivenBack = false;
                // The acquisition's own session, not a lookup: a Clear or prune while this browse queued is a
                // quiet commit into a session nothing routes to, never a thrown key.
                return await RunOnLockedTabAsync(
                    acquisition.Session, acquisition.Tab,
                    StampPolicy.Restamp(RefNamespace.Image), supersedeAlways: true, work, ct);
            }
        }

        return new TabOutcome<T>.AcquireExhausted();
    }

    // The tab the last call of any kind touched. A closed current tab is the closed wall, never a lost session.
    public Task<TabOutcome<T>> OnCurrentTabAsync<T>(
        string sessionId,
        StampPolicy stamping,
        Func<TabWorkContext, Task<T>> work,
        CancellationToken ct = default) =>
        OnLockedCurrentTabAsync(
            sessionId, (session, tab) => RunOnLockedTabAsync(session, tab, stamping, supersedeAlways: false, work, ct), ct);

    private async Task<TabOutcome<T>> OnLockedCurrentTabAsync<T>(
        string sessionId, Func<BrowserSession, BrowserTab, Task<TabOutcome<T>>> run, CancellationToken ct)
    {
        var session = _sessions.GetValueOrDefault(sessionId);
        while (true)
        {
            if (session?.CurrentTab is not { } tab)
            {
                return new TabOutcome<T>.NoSession();
            }

            using var tabLock = await LockTabAsync(tab, ct);

            // Current moved while this call queued (most often a popup adopted): touching the tab read first
            // would take current back from the one that replaced it.
            if (!ReferenceEquals(session.CurrentTab, tab))
            {
                continue;
            }

            if (tab.Page.IsClosed)
            {
                return new TabOutcome<T>.Closed(tab.RequestedUrl);
            }

            return await run(session, tab);
        }
    }

    // Refuses when the session no longer holds the URL: another tab would attach its refs to this page's text.
    // The context is part of the address: one URL may be open both anonymously and as a person.
    public async Task<TabOutcome<T>> OnUrlAsync<T>(
        string sessionId,
        string url,
        IBrowserContext context,
        StampPolicy stamping,
        Func<TabWorkContext, Task<T>> work,
        CancellationToken ct = default)
    {
        var session = _sessions.GetValueOrDefault(sessionId);
        if (session is null)
        {
            return new TabOutcome<T>.NoSession();
        }

        if (session.FindByUrl(url, context) is not { } tab)
        {
            return new TabOutcome<T>.AddressedTabGone(url);
        }

        using var tabLock = await LockTabAsync(tab, ct);
        if (tab.Page.IsClosed)
        {
            return new TabOutcome<T>.Closed(tab.RequestedUrl);
        }

        // Re-navigated while this call queued.
        if (tab.RequestedUrl != url && tab.FinalUrl != url)
        {
            return new TabOutcome<T>.AddressedTabGone(url);
        }

        return await RunOnLockedTabAsync(session, tab, stamping, supersedeAlways: false, work, ct);
    }

    // On the tab that stamped the ref, or the routing wall answers before any DOM is asked.
    public async Task<TabOutcome<T>> OnRefAsync<T>(
        string sessionId,
        string refString,
        StampPolicy stamping,
        Func<TabWorkContext, Task<T>> work,
        CancellationToken ct = default)
    {
        if (RouteToWall<T>(sessionId, refString, out var session, out var tab) is { } wall)
        {
            return wall;
        }

        using var tabLock = await LockTabAsync(tab!, ct);
        if (tab!.Page.IsClosed)
        {
            return new TabOutcome<T>.Closed(tab.RequestedUrl);
        }

        if (ReRouteUnderLock<T>(sessionId, refString) is { } lateWall)
        {
            return lateWall;
        }

        return await RunOnLockedTabAsync(session!, tab, stamping, supersedeAlways: false, work, ct);
    }

    // A restamp or re-browse that finished while this call queued already superseded the ref; running anyway
    // would land on the vague not-found the walls replace. Still routing, or unknown: the tab already chosen.
    private TabOutcome<T>? ReRouteUnderLock<T>(string sessionId, string refString) =>
        RouteRef(sessionId, refString) switch
        {
            RefRouting.Superseded superseded => new TabOutcome<T>.Superseded(superseded.Url, superseded.CurrentUrl),
            RefRouting.Closed closed => new TabOutcome<T>.Closed(closed.Url),
            _ => null
        };

    // A ref whose range aged out of the registry (or was never issued) falls to the current tab, whose DOM
    // answers the ordinary not-found (ADR-0034); Unknown only when no current tab remains.
    private TabOutcome<T>? RouteToWall<T>(
        string sessionId, string refString, out BrowserSession? session, out BrowserTab? tab)
    {
        session = _sessions.GetValueOrDefault(sessionId);
        switch (RouteRef(sessionId, refString))
        {
            case RefRouting.NoSession:
                tab = null;
                return new TabOutcome<T>.NoSession();
            case RefRouting.Superseded superseded:
                tab = null;
                return new TabOutcome<T>.Superseded(superseded.Url, superseded.CurrentUrl);
            case RefRouting.Closed closed:
                tab = null;
                return new TabOutcome<T>.Closed(closed.Url);
            case RefRouting.Routed routed:
                tab = routed.Tab;
                break;
            default:
                tab = session?.CurrentTab;
                break;
        }

        if (session is null)
        {
            return new TabOutcome<T>.NoSession();
        }

        return tab is null ? new TabOutcome<T>.Unknown() : null;
    }
}