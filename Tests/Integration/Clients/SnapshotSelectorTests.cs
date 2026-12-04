using Domain.Contracts;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// A scoped snapshot that comes back empty has two causes the model must tell apart: the selector
// named nothing on the page, or it named elements that hold nothing a snapshot lists (text, not
// headings or controls). Both read as an empty success, and the model went on guessing selectors
// for a rating that web_browse could have read (amazon.es, 2026-12-03).
[Collection(PlaywrightCollections.IsolatedSessionsC)]
public class SnapshotSelectorTests(IsolatedSessionBrowserFixture fixture)
{
    [SkippableFact]
    public async Task ASelectorThatMatchesNothing_SaysSo()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await HermeticPage.PrepareAsync(fixture.Browser, sessionId, "<h1>The page</h1>");

            var result = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId, "#nowhere"));

            result.SelectorMatches.ShouldBe(0);
            result.Snapshot.ShouldBe("");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    [SkippableFact]
    public async Task ASelectorThatMatchesTextOnly_CountsWhatItMatched()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await HermeticPage.PrepareAsync(fixture.Browser, sessionId,
                "<span id=\"price\">€11.99</span><span id=\"stock\">Temporarily out of stock.</span>");

            var result = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId, "#price, #stock"));

            result.SelectorMatches.ShouldBe(2);
            result.RefCount.ShouldBe(0);
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    [SkippableFact]
    public async Task AnUnscopedSnapshot_CountsNoMatches()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await HermeticPage.PrepareAsync(fixture.Browser, sessionId, "<button>Go</button>");

            var result = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));

            result.SelectorMatches.ShouldBeNull();
            result.RefCount.ShouldBe(1);
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }
}