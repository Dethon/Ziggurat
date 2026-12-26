using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// The pool: which tab a browse lands on, popups adopted, the least recently touched tab evicted at the cap,
// and the per-tab lock.
public partial class BrowserSessionManager
{
    // An exact match (asked-for or landed-on address) is reloaded in place, else a new tab opens. Under the
    // session's own gate, so two parallel browses get two tabs and sessions never queue behind each other.
    private async Task<TabAcquisition> AcquireTabForBrowseAsync(
        string sessionId, string url, IBrowserContext context, CancellationToken ct = default)
    {
        var session = await GetOrCreateAsync(sessionId, ct);

        await session.PoolGate.WaitAsync(ct);
        BrowserTab? evicted = null;
        try
        {
            session.DropClosedTabs();

            if (session.FindByUrl(url, context) is { } match)
            {
                // One in the person's hands refuses the browse, which is then no move of the agent's.
                if (match.Lending is null)
                {
                    // So a later closed wall names the URL the model most recently used.
                    match.RequestedUrl = url;
                    Touch(session, match);
                }

                return new TabAcquisition(session, match, Reused: true);
            }

            // The page first: a failure to open one must not have already evicted an innocent tab.
            var page = await context.NewPageAsync();
            evicted = session.EvictLruIfAtCap(_tabCap);
            return new TabAcquisition(session, Admit(session, sessionId, page, url, context), Reused: false);
        }
        finally
        {
            session.PoolGate.Release();
            if (evicted is not null)
            {
                await CloseEvictedAsync(evicted);
            }
        }
    }

    // A page the site opened (target=_blank, window.open) joins the pool rather than leaking: it counts
    // against the cap, becomes current, and is left pending for the action whose click spawned it.
    private async Task<BrowserTab?> AdoptPopupAsync(
        string sessionId, IPage popup, BrowserTab? opener = null, CancellationToken ct = default)
    {
        var session = _sessions.GetValueOrDefault(sessionId);
        if (session is null)
        {
            // Nothing owns the page and nothing will: close it rather than leak it.
            if (!popup.IsClosed)
            {
                try
                {
                    await popup.CloseAsync();
                }
                catch (PlaywrightException)
                {
                    // Already gone.
                }
            }

            return null;
        }

        await session.PoolGate.WaitAsync(ct);
        BrowserTab? evicted = null;
        try
        {
            session.DropClosedTabs();
            evicted = session.EvictLruIfAtCap(_tabCap);
            // The opener's context: the browser opened the popup in its cookies, and a tab misfiled under
            // another context would be reused by that context's browses.
            var tab = Admit(
                session, sessionId, popup, SafeUrl(popup), opener?.Context ?? popup.Context, adopted: true,
                opener?.Lending);

            // Pending on its opener alone: held session-wide, a parallel action on another tab claimed it.
            if (tab.Lending is null)
            {
                opener?.OfferPopup(tab);
            }

            return tab;
        }
        finally
        {
            session.PoolGate.Release();
            if (evicted is not null)
            {
                await CloseEvictedAsync(evicted);
            }
        }
    }

    // Under the tab's own lock, so an in-flight snapshot or fetch finishes first. The pool gate is already
    // released here: gate before tab lock, never the reverse.
    private async Task CloseEvictedAsync(BrowserTab evicted)
    {
        using (await LockTabAsync(evicted))
        {
            await CloseTabPageAsync(evicted);
        }
    }

    private BrowserTab Admit(
        BrowserSession session, string sessionId, IPage page, string url, IBrowserContext context,
        bool adopted = false, string? lending = null)
    {
        var tab = new BrowserTab(page, url, context) { Lending = lending };
        HandlePageEvents(sessionId, tab);
        session.AddTab(tab);
        // A window the person's page opened is not where the agent's next call goes.
        if (lending is null)
        {
            session.TouchCurrent(tab, adopted);
        }

        session.LastAccessedAt = _timeProvider.GetUtcNow();
        return tab;
    }

    private void HandlePageEvents(string sessionId, BrowserTab tab)
    {
        tab.Page.Dialog += async (_, dialog) => await tab.AnswerAsync(dialog);
        tab.Page.Download += (_, download) =>
        {
            if (!tab.Note(() => _files.KeepAsync(sessionId, download)))
            {
                _ = PageFiles.StopAsync(download);
            }
        };

        // Popups of popups join too, so nothing the site creates outlives the session unowned.
        tab.Page.Popup += async (_, popup) =>
        {
            try
            {
                await AdoptPopupAsync(sessionId, popup, tab);
            }
            catch
            {
                // An adoption race with a dying session must not take the event loop down.
            }
        };
    }

    // Handed over exactly once, and only to an action on the tab whose click opened it.
    private BrowserTab? TakePendingPopup(string sessionId, BrowserTab tab)
    {
        if (!_sessions.ContainsKey(sessionId))
        {
            return null;
        }

        return tab.TakePopup();
    }

    internal static string SafeUrl(IPage page)
    {
        try
        {
            return page.Url;
        }
        catch
        {
            return "about:blank";
        }
    }

    // Every routed call, view_image included. Answers the touch's place in the order, for the call's tail.
    private long Touch(BrowserSession session, BrowserTab tab)
    {
        var touch = session.TouchCurrent(tab);
        session.LastAccessedAt = _timeProvider.GetUtcNow();
        return touch;
    }

    // Beside the address it was asked for: redirects split the two, and reuse matches either.
    private void NoteFinalUrl(BrowserSession session, BrowserTab tab, string url, long startedAt)
    {
        // A popup adopted before its navigation committed is known as about:blank, a recovery nobody can
        // browse; once it lands somewhere real, that is the address its walls name.
        if (tab.RequestedUrl == "about:blank" && url is not ("" or "about:blank"))
        {
            tab.RequestedUrl = url;
        }

        tab.FinalUrl = url;
        if (_sessions.ContainsKey(session.SessionId))
        {
            session.TouchAfterWork(tab, startedAt);
            session.LastAccessedAt = _timeProvider.GetUtcNow();
        }
    }

    // One operation a tab (navigation, action, snapshot, image fetch), so a mid-navigation read cannot answer
    // with a half-replaced DOM. Tabs of one session do not serialize against each other.
    private async Task<IDisposable> LockTabAsync(BrowserTab tab, CancellationToken ct = default)
    {
        await tab.Gate.WaitAsync(ct);
        return new LockReleaser(tab.Gate);
    }

    private sealed class LockReleaser(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;

        public void Dispose()
        {
            // A double dispose must not inflate the count.
            Interlocked.Exchange(ref _gate, null)?.Release();
        }
    }
}

internal record TabAcquisition(BrowserSession Session, BrowserTab Tab, bool Reused);