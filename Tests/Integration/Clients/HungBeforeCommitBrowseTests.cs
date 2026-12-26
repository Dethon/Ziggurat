using Domain.Contracts;
using Domain.Judgments;
using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// A page can hold its thread before the browser has said it committed: its site answered at once, and
// the navigation still waits out its whole time on a tab that says it is at about:blank. A script that
// freezes its page at once may beat that word on a busy machine, as HungPageBrowseTests' did in a run
// beside 32 busy cores; one run as the page is made always does.
[Collection(PlaywrightCollections.IsolatedSessionsA)]
public class HungBeforeCommitBrowseTests(IsolatedSessionBrowserFixture fixture)
{
    [SkippableFact]
    public async Task APageThatHangsBeforeItCommits_EndsTheBrowseAsUnresponsive_AndTheSessionBrowsesOn()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        // As in HungPageBrowseTests.
        var clock = new ArmedClock();
        await using var browser = new PlaywrightWebBrowser(
            browserFactory: TestPlaywright.Camoufox(fixture.WsEndpoint), navigationDeadline: TimeSpan.FromSeconds(10), clock: clock);
        var hungHost = $"hung-{Guid.NewGuid():N}.test";
        var live = $"https://live-{Guid.NewGuid():N}.test";
        await browser.AddInitScriptOnContextAsync($"if (location.hostname === '{hungHost}') for (;;) {{}}");
        await browser.RouteOnContextAsync($"https://{hungHost}/**", route => FulfillAsync(route, "<p>Searching for it.</p>"));
        await browser.RouteOnContextAsync($"{live}/**", route => FulfillAsync(route,
            "<article><h1>Results</h1><p>What a reader came for, long enough to be the page's content.</p></article>"));

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var browse = browser.NavigateAsync(
                new BrowseRequest(sessionId, $"https://{hungHost}/search") { Caller = JudgmentCaller.None });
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
        route.FulfillAsync(new() { Status = 200, ContentType = "text/html", Body = $"<!DOCTYPE html><html><body>{body}</body></html>" });
}