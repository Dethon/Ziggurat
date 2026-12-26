using Domain.Contracts;
using Domain.Judgments;
using Microsoft.Playwright;

namespace Infrastructure.Clients.Browser;

// The escape hatch: what tests arrange pages and read them through. Each rides a tab intent, so none keeps
// session bookkeeping of its own. A test's script may wait as long as it likes: it is asked of Playwright itself.
public partial class PlaywrightWebBrowser
{
    // The current page read as it stands: no navigation, no overlay pass, and nobody's judgment.
    internal async Task<BrowseResult> GetCurrentPageAsync(string sessionId, CancellationToken ct = default)
    {
        var outcome = await _sessions.OnCurrentTabAsync(sessionId, StampPolicy.None,
            ctx => ReadAsItStandsAsync(
                new BrowseRequest(SessionId: sessionId, Url: ctx.UrlBefore) { Caller = JudgmentCaller.None }, ctx, ct),
            ct);
        return outcome is TabOutcome<BrowseResult>.Ran ran
            ? ran.Result
            : new BrowseResult(sessionId, "", BrowseStatus.SessionNotFound,
                null, null, 0, false, null, null, null, $"No page to read: {outcome}");
    }

    internal Task CloseSessionAsync(string sessionId) => _sessions.CloseAsync(sessionId);

    public async Task EvaluateOnSessionAsync(string sessionId, string script)
    {
        await EvaluateOnSessionAsync<object?>(sessionId, script);
    }

    internal async Task<T> EvaluateOnSessionAsync<T>(string sessionId, string script)
    {
        var outcome = await _sessions.OnCurrentTabAsync(sessionId, StampPolicy.None,
            ctx => ctx.Page.Playwright.EvaluateAsync<T>(script));
        return outcome is TabOutcome<T>.Ran ran
            ? ran.Result
            : throw new InvalidOperationException($"Session '{sessionId}' not found");
    }

    // For a test whose awaited tab change never came. Changes nothing.
    internal string DescribeTabs(string sessionId) =>
        _sessions.Get(sessionId) is not { } session
            ? "no such session"
            : string.Join("; ", session.Tabs.Select(tab =>
                $"{(tab.Page.IsClosed ? "closed" : BrowserSessionManager.SafeUrl(tab.Page))}{(ReferenceEquals(tab, session.CurrentTab) ? " (current)" : "")}"));

    // Answers an address before any page asks, so a hermetic test needs no live third party. Routes die with
    // the context on reconnect: register before navigating. A person's page is routed on their context.
    internal async Task RouteOnContextAsync(string url, Func<IRoute, Task> handler, string? person = null)
    {
        await EnsureInitializedAsync();
        await (await ContextForAsync(person)).RouteAsync(url, handler);
    }

    // Runs in each page ahead of its own scripts and of its commit, so a test can make one hang before that.
    internal async Task AddInitScriptOnContextAsync(string script)
    {
        await EnsureInitializedAsync();
        await (await ContextForAsync(null)).AddInitScriptAsync(script);
    }

    // Answers a fake CDN address from inside the session's page.
    internal async Task RouteOnSessionAsync(string sessionId, string url, Func<IRoute, Task> handler)
    {
        var outcome = await _sessions.OnCurrentTabAsync(sessionId, StampPolicy.None,
            async ctx =>
            {
                await ctx.Page.Playwright.RouteAsync(url, handler);
                return true;
            });
        if (outcome is not TabOutcome<bool>.Ran)
        {
            throw new InvalidOperationException($"Session '{sessionId}' not found");
        }
    }

    internal async Task AnnotateImagesOnSessionAsync(string sessionId)
    {
        var outcome = await _sessions.OnCurrentTabAsync(
            sessionId, StampPolicy.Restamp(RefNamespace.Image),
            async ctx =>
            {
                await ctx.StampAsync(start => MarkForReadingAsync(ctx.Page, start));
                return true;
            });

        if (outcome is not TabOutcome<bool>.Ran)
        {
            throw new InvalidOperationException($"Session '{sessionId}' not found");
        }
    }

    // The idle policy without waiting out the prune timer, which alone prunes in production.
    internal Task PruneIdleAsync() => _sessions.PruneIdleAsync();
}