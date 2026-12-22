using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// A tab put in the person's hands and taken back. While it is theirs every intent answers WithThePerson.
public partial class BrowserSessionManager
{
    // The tab open at the address, in the first of the contexts that has it, once the work on it is done; null
    // where there is none, or the person has it already.
    internal async Task<(BrowserTab Tab, string Lending)?> LendAsync(
        string sessionId, string url, IReadOnlyList<IBrowserContext> contexts, CancellationToken ct = default)
    {
        if (_sessions.GetValueOrDefault(sessionId) is not { } session
            || contexts.Select(context => session.FindByUrl(url, context) ?? session.Tabs.FirstOrDefault(tab =>
                    ReferenceEquals(tab.Context, context) && SafeUrl(tab.Page) == url))
                .FirstOrDefault(tab => tab is not null) is not { } found)
        {
            return null;
        }

        using var tabLock = await LockTabAsync(found, ct);
        var lending = Guid.NewGuid().ToString("N");
        return !found.Page.IsClosed && session.TryLend(found, lending) ? (found, lending) : null;
    }

    // Read as it stands from here on, like a page an action led to: loading it again would lose what the person
    // did there. Its refs were stamped before they touched it, so they are gone.
    // `current` is the page the next call that names none goes to; null leaves the agent where it is.
    internal void TakeBack(string sessionId, string lending, IPage? current)
    {
        if (_sessions.GetValueOrDefault(sessionId) is not { } session)
        {
            return;
        }

        session.DropClosedTabs();
        foreach (var tab in session.Tabs.Where(tab => tab.Lending == lending).ToList())
        {
            var url = SafeUrl(tab.Page);
            session.SupersedeRangesOf(tab);
            tab.TakePopup();
            tab.RequestedUrl = tab.RequestedUrl == "about:blank" ? url : tab.RequestedUrl;
            tab.FinalUrl = url;
            tab.LeftByAction = true;
            tab.GivenBack = true;
            tab.Lending = null;
            if (ReferenceEquals(tab.Page, current))
            {
                Touch(session, tab);
            }
        }

        session.LastAccessedAt = _timeProvider.GetUtcNow();
    }
}