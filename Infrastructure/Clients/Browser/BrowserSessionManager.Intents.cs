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

    // Its document is a new one unless the work finds otherwise: a same-URL re-browse reloads the DOM.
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
                    StampPolicy.Restamp(RefNamespace.Image), replaced: true, work, ct);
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
            sessionId, (session, tab) => RunOnLockedTabAsync(session, tab, stamping, replaced: null, work, ct), ct);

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
                return Gone<T>(tab.RequestedUrl, tab.Hung);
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
            return Gone<T>(tab.RequestedUrl, tab.Hung);
        }

        // Re-navigated while this call queued.
        if (tab.RequestedUrl != url && tab.FinalUrl != url)
        {
            return new TabOutcome<T>.AddressedTabGone(url);
        }

        return await RunOnLockedTabAsync(session, tab, stamping, replaced: null, work, ct);
    }

    // On the tab that stamped the ref, or the routing wall answers before any DOM is asked.
    public Task<TabOutcome<T>> OnRefAsync<T>(
        string sessionId,
        string refString,
        StampPolicy stamping,
        Func<TabWorkContext, Task<T>> work,
        CancellationToken ct = default) =>
        OnLockedRefTabAsync(
            sessionId, refString,
            (session, tab) => RunOnLockedTabAsync(session, tab, stamping, replaced: null, work, ct), ct);

    private async Task<TabOutcome<T>> OnLockedRefTabAsync<T>(
        string sessionId, string refString, Func<BrowserSession, BrowserTab, Task<TabOutcome<T>>> run,
        CancellationToken ct)
    {
        var routing = RouteRef(sessionId, refString);
        if (StaleWallOf<T>(routing) is { } wall)
        {
            return wall;
        }

        if (_sessions.GetValueOrDefault(sessionId) is not { } session)
        {
            return new TabOutcome<T>.NoSession();
        }

        // A ref whose range aged out of the registry (or was never issued) falls to the current tab, whose DOM
        // answers the ordinary not-found (ADR-0034); Unknown only when no current tab remains.
        if ((routing is RefRouting.Routed routed ? routed.Tab : session.CurrentTab) is not { } tab)
        {
            return new TabOutcome<T>.Unknown();
        }

        using var tabLock = await LockTabAsync(tab, ct);
        if (tab.Page.IsClosed)
        {
            return Gone<T>(tab.RequestedUrl, tab.Hung);
        }

        // A restamp or re-browse that finished while this call queued already superseded the ref; running anyway
        // would land on the vague not-found the walls replace. Still routing, or unknown: the tab already chosen.
        return StaleWallOf<T>(RouteRef(sessionId, refString)) ?? await run(session, tab);
    }

    private static TabOutcome<T>? StaleWallOf<T>(RefRouting routing) => routing switch
    {
        RefRouting.Superseded superseded => new TabOutcome<T>.Superseded(superseded.Url, superseded.CurrentUrl),
        RefRouting.Closed closed => Gone<T>(closed.Url, closed.Hung),
        _ => null
    };

    private static TabOutcome<T> Gone<T>(string url, bool hung) =>
        hung ? new TabOutcome<T>.Unresponsive(url) : new TabOutcome<T>.Closed(url);
}