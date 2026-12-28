using System.Collections.Concurrent;
using System.Text.Json;
using Domain.Contracts;
using Domain.Judgments;
using Infrastructure.Clients.Browser;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// A route-fulfilled anchor page for the browser tests that only need a document to inject markup
// onto. These used to navigate example.com, which made every one of them lean on a live third
// party for a blank canvas: a bare test run must stay green with the network's third parties
// unreachable, and the anchor is the one place that dependency hid.
internal static class HermeticPage
{
    public const string AnchorUrl = "https://hermetic-anchor.test/";

    // A second origin, for a case whose claim is two different sites side by side. Both answer any
    // path and query with the same blank page.
    public const string OtherUrl = "https://hermetic-other.test/";

    // The route goes on the context, and the context outlives every case: the backend is refcounted
    // across the whole run, so registering per call stacked one more handler for the same URL on it
    // every time, none of them ever removed. They all answer identically, so nothing was wrong with
    // the page — but Playwright consults them on every request the context makes, and dozens of
    // dead handlers is work every navigation in the run pays for and no case asked for.
    //
    // One registration per browser, then. Keyed on the instance rather than a bare flag because a
    // pool that hands back a different browser must get its own route — and memoised as the task
    // rather than as a flag set afterwards, so callers racing into the first registration await
    // that one instead of starting a second beside it.
    private static readonly Dictionary<PlaywrightWebBrowser, Task> _routed = [];

    private static readonly ConcurrentDictionary<PlaywrightWebBrowser, string> _standing = [];

    // For a case that only needs a document to put its markup into: the one page its browser keeps for them,
    // emptied. A browse apiece was most of what these cases cost, and their lanes were the run's longest
    // chains. A lane is serial, so nobody else is on it; a case that sent it elsewhere, or opened a tab
    // beside it, costs the next one a page opened afresh. One whose claim is of a page's own load, or of a
    // session's first refs, opens its own (PrepareAsync).
    public static async Task WithMarkupAsync(
        PlaywrightWebBrowserFixture fixture, string markup, Func<string, string, Task> test)
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");
        var browser = fixture.Browser;
        var sessionId = _standing.GetOrAdd(browser, _ => $"standing-{Guid.NewGuid():N}");
        if (browser.DescribeTabs(sessionId) == $"{AnchorUrl} (current)")
        {
            await InjectAsync(browser, sessionId, "");
            await browser.EvaluateOnSessionAsync(sessionId, "() => { document.title = 'anchor'; window.scrollTo(0, 0); }");
            await InjectAsync(browser, sessionId, markup);
        }
        else
        {
            await browser.CloseSessionAsync(sessionId);
            await PrepareAsync(browser, sessionId, markup);
        }

        var snapshot = await browser.SnapshotAsync(new SnapshotRequest(sessionId));
        await test(sessionId, snapshot.Snapshot.ShouldNotBeNull(snapshot.ErrorMessage));
    }

    // For cases run beside each other, or whose claim is of a session's own: a page opened for the case and closed after.
    public static Task WithOwnPageAsync(
        PlaywrightWebBrowserFixture fixture, string markup, Func<string, string, Task> test)
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");
        return WithOwnPageAsync(fixture.Browser, markup, test);
    }

    public static async Task WithOwnPageAsync(
        PlaywrightWebBrowser browser, string markup, Func<string, string, Task> test)
    {
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await PrepareAsync(browser, sessionId, markup);
            var snapshot = await browser.SnapshotAsync(new SnapshotRequest(sessionId));
            await test(sessionId, snapshot.Snapshot.ShouldNotBeNull(snapshot.ErrorMessage));
        }
        finally
        {
            await browser.CloseSessionAsync(sessionId);
        }
    }

    public static async Task PrepareAsync(PlaywrightWebBrowser browser, string sessionId, string markup)
    {
        await EnsureRouteAsync(browser);

        var nav = await browser.NavigateAsync(new BrowseRequest(sessionId, AnchorUrl) { Caller = JudgmentCaller.None });
        nav.Status.ShouldBe(BrowseStatus.Success, nav.ErrorMessage);

        await InjectAsync(browser, sessionId, markup);
    }

    public static Task EnsureRouteAsync(PlaywrightWebBrowser browser)
    {
        lock (_routed)
        {
            if (!_routed.TryGetValue(browser, out var registration))
            {
                registration = browser.RouteOnContextAsync("https://hermetic-*.test/**", route => route.FulfillAsync(new()
                {
                    ContentType = "text/html",
                    Body = "<!DOCTYPE html><html><head><title>anchor</title></head><body></body></html>"
                }));
                _routed[browser] = registration;
            }

            return registration;
        }
    }

    // The markup goes in and the annotator measures what it rendered, so the write has to be laid
    // out before the measurement reads it. Setting innerHTML only dirties layout; nothing computes
    // a box until something asks for one. On a warm container the next round trip is slow enough
    // to hide that, and every case here passed for it — on a cold one the measure arrived first
    // and read zeros, and an image the case had sized in pixels filtered out as furniture.
    // Reading offsetHeight forces the reflow in the same evaluation that wrote the markup.
    public static async Task InjectAsync(PlaywrightWebBrowser browser, string sessionId, string markup)
    {
        await browser.EvaluateOnSessionAsync<int>(
            sessionId,
            $$"""
              () => {
                  document.body.innerHTML = {{JsonSerializer.Serialize(markup)}};
                  return document.body.offsetHeight;
              }
              """);
    }
}