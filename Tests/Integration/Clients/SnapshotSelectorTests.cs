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

    // Each match was walked on its own, so a control inside two of them was listed twice, the second time
    // under a new number: the ref somebody held from an earlier snapshot was gone.
    [SkippableFact]
    public async Task ASelectorMatchingOneElementInsideAnother_ListsWhatIsInThemOnce_UnderTheRefItHad()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await HermeticPage.PrepareAsync(fixture.Browser, sessionId, "<div><div><button>Pay</button></div></div>");
            var whole = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));

            var scoped = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId, "div"));

            scoped.SelectorMatches.ShouldBe(2);
            scoped.Snapshot.ShouldBe(whole.Snapshot);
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

    private const string Shop =
        """
        <nav aria-label="Site"><a href="/">Home</a><a href="/offers">Offers</a></nav>
        <form aria-label="Checkout">
          <label>Card number <input name="card"></label>
          <button type="button">Pay now</button>
        </form>
        <form aria-label="Newsletter"><label>Email <input type="email"></label><button type="button">Subscribe</button></form>
        """;

    [SkippableFact]
    public async Task ASelectorTheBrowserCannotParse_IsNamedAsSuch_NotThrown()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await HermeticPage.PrepareAsync(fixture.Browser, sessionId, Shop);

            var result = await fixture.Browser.SnapshotAsync(
                new SnapshotRequest(sessionId, "form:has-text(\"Pay\")"));

            result.Refusal.ShouldBe(SnapshotRefusal.InvalidSelector);
            result.ErrorMessage.ShouldBeNull();
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // By what the page calls things, the only handle its reader has: the elements so named, each
    // under the regions it sits in, and nothing else of the page.
    [SkippableFact]
    public async Task AFind_ListsWhatIsSoNamed_UnderTheRegionsItSitsIn()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await HermeticPage.PrepareAsync(fixture.Browser, sessionId, Shop);
            var whole = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot!;

            var found = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId) { Find = "pay" });

            var snapshot = found.Snapshot.ShouldNotBeNull();
            snapshot.ShouldContain("form \"Checkout\"");
            SnapshotRefs.RefOf(snapshot, "Pay now").ShouldBe(SnapshotRefs.RefOf(whole, "Pay now"));
            snapshot.ShouldNotContain("Home");
            snapshot.ShouldNotContain("Card number");
            snapshot.ShouldNotContain("Newsletter");
            found.RefCount.ShouldBe(1);
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    [SkippableFact]
    public async Task ANear_ListsTheRegionAroundTheRef_AndNothingElse()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await HermeticPage.PrepareAsync(fixture.Browser, sessionId, Shop);
            var whole = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot!;

            var near = await fixture.Browser.SnapshotAsync(
                new SnapshotRequest(sessionId) { Near = SnapshotRefs.RefOf(whole, "Card number") });

            var snapshot = near.Snapshot.ShouldNotBeNull();
            snapshot.ShouldStartWith("- form \"Checkout\"");
            SnapshotRefs.RefOf(snapshot, "Pay now").ShouldBe(SnapshotRefs.RefOf(whole, "Pay now"));
            snapshot.ShouldNotContain("Subscribe");
            snapshot.ShouldNotContain("Home");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }
}