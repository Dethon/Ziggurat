using Domain.Contracts;
using Domain.Judgments;
using Infrastructure.Clients.Browser;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// A site that never answers leaves its tab at about:blank too, and that tab is alive: the browse timed out,
// and no page stopped responding (HungBeforeCommitBrowseTests).
[Collection(PlaywrightCollections.IsolatedSessionsB)]
public class UnansweredBrowseTests(IsolatedSessionBrowserFixture fixture)
{
    [SkippableFact]
    public async Task ASiteThatNeverAnswers_TimesOut_AndIsNotCalledUnresponsive()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await using var browser = new PlaywrightWebBrowser(
            browserFactory: TestPlaywright.Camoufox(fixture.WsEndpoint), navigationDeadline: TimeSpan.FromSeconds(5));
        var silent = $"https://silent-{Guid.NewGuid():N}.test";
        var over = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await browser.RouteOnContextAsync($"{silent}/**", async route =>
        {
            await over.Task;
            await route.AbortAsync();
        });

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var result = await browser.NavigateAsync(
                    new BrowseRequest(sessionId, $"{silent}/search") { Caller = JudgmentCaller.None })
                .WaitAsync(TimeSpan.FromMinutes(1));

            result.Status.ShouldBe(BrowseStatus.Error, result.ErrorMessage);
            result.Failure.ShouldBe(BrowseFailure.Unreachable);
            result.ErrorMessage.ShouldNotBeNull().ShouldContain("did not respond in time");
        }
        finally
        {
            over.SetResult();
            await browser.CloseSessionAsync(sessionId);
        }
    }
}