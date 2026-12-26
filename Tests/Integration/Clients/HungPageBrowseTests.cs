using Domain.Contracts;
using Domain.Judgments;
using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// A page whose own script holds its thread answers no call made on it, and page.content() has no
// timeout of its own: on 2026-11-27 a browse of a torrent index waited on one for 35 minutes,
// holding its tab and the turn that asked, until the session's idle prune closed the page.
[Collection(PlaywrightCollections.IsolatedSessionsE)]
public class HungPageBrowseTests(IsolatedSessionBrowserFixture fixture)
{
    private const string HangingPage =
        "<!DOCTYPE html><html><head><title>Searching</title></head><body><p>Searching for it.</p>"
        + "<script>setTimeout(() => { for (;;) {} }, 0);</script></body></html>";

    private const string LivePage =
        "<!DOCTYPE html><html><head><title>Results</title></head><body><article><h1>Results</h1>"
        + "<p>What a reader came for, long enough to be the page's content.</p></article></body></html>";

    [SkippableFact]
    public async Task APageWhoseScriptHoldsItsThread_EndsTheBrowseAsUnresponsive_AndTheSessionBrowsesOn()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        // Both bounds in full are a minute and a half of a core held by the page. Playwright's goes by the
        // system's clock, so it is named here, and still leaves the live page time on a loaded machine; the
        // read's is BoundedPage's own, gone past once it waits.
        var clock = new ArmedClock();
        await using var browser = new PlaywrightWebBrowser(
            browserFactory: TestPlaywright.Camoufox(fixture.WsEndpoint), navigationDeadline: TimeSpan.FromSeconds(10), clock: clock);
        var hung = $"https://hung-{Guid.NewGuid():N}.test";
        var live = $"https://live-{Guid.NewGuid():N}.test";
        await browser.RouteOnContextAsync($"{hung}/**", route => FulfillAsync(route, HangingPage));
        await browser.RouteOnContextAsync($"{live}/**", route => FulfillAsync(route, LivePage));

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var browse = browser.NavigateAsync(
                new BrowseRequest(sessionId, $"{hung}/search") { Caller = JudgmentCaller.None });
            await clock.AdvancePastAsync(BoundedPage.Deadline);
            var result = await browse.WaitAsync(TimeSpan.FromMinutes(1));

            result.Status.ShouldBe(BrowseStatus.Error, result.ErrorMessage);
            result.ErrorMessage.ShouldNotBeNull().ShouldContain("stopped responding");

            var next = await browser.NavigateAsync(
                    new BrowseRequest(sessionId, $"{live}/") { Caller = JudgmentCaller.None })
                .WaitAsync(TimeSpan.FromMinutes(1));
            next.Status.ShouldBe(BrowseStatus.Success, next.ErrorMessage);
            next.Content.ShouldNotBeNull().ShouldContain("What a reader came for");
        }
        finally
        {
            await browser.CloseSessionAsync(sessionId);
        }
    }

    private static Task FulfillAsync(IRoute route, string body) =>
        route.FulfillAsync(new() { Status = 200, ContentType = "text/html", Body = body });
}