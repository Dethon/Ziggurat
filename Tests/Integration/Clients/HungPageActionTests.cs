using Domain.Contracts;
using Domain.Judgments;
using Infrastructure.Clients.Browser;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// A key is answered once the page's own thread has taken it, and Playwright gives that no timeout: one whose
// handler never returned held the tab, and the turn that pressed it, until the ten minutes a call may work were up.
[Collection(PlaywrightCollections.IsolatedSessionsE)]
public class HungPageActionTests(IsolatedSessionBrowserFixture fixture)
{
    // Says that it has the key before it hangs, so the clock moves only once the press is what is waited for.
    private const string HangsOnAKey =
        "<!DOCTYPE html><html><head><title>Board</title></head><body><p>Press a key to move.</p><script>"
        + "addEventListener('keydown', () => { navigator.sendBeacon('/taken'); for (;;) {} });</script></body></html>";

    [SkippableFact]
    public async Task AKeyWhoseHandlerNeverReturns_EndsTheCallAsUnresponsive()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var clock = new ArmedClock();
        await using var browser = new PlaywrightWebBrowser(browserFactory: TestPlaywright.Camoufox(fixture.WsEndpoint), clock: clock);
        var site = $"https://hangs-on-a-key-{Guid.NewGuid():N}.test";
        var taken = new TaskCompletionSource();
        await browser.RouteOnContextAsync($"{site}/**", route =>
        {
            if (new Uri(route.Request.Url).AbsolutePath == "/taken")
            {
                taken.TrySetResult();
            }

            return route.FulfillAsync(new() { Status = 200, ContentType = "text/html", Body = HangsOnAKey });
        });

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            (await browser.NavigateAsync(new BrowseRequest(sessionId, $"{site}/") { Caller = JudgmentCaller.None }))
                .Status.ShouldBe(BrowseStatus.Success);

            var pressing = browser.ActionAsync(new WebActionRequest(sessionId, null, WebActionType.Press, "ArrowUp"));
            await taken.Task.WaitAsync(TimeSpan.FromMinutes(1));
            await clock.AdvancePastLiveAsync(BoundedPage.Deadline, by: BoundedPage.Deadline);
            var pressed = await pressing.WaitAsync(TimeSpan.FromMinutes(1));

            pressed.ErrorMessage.ShouldNotBeNull().ShouldContain("stopped responding");
        }
        finally
        {
            await browser.CloseSessionAsync(sessionId);
        }
    }
}