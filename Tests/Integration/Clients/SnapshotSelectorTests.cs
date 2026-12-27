using System.Text.RegularExpressions;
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
        await HermeticPage.WithMarkupAsync(fixture, "<h1>The page</h1>", async (sessionId, _) =>
        {
            var result = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId, "#nowhere"));

            result.SelectorMatches.ShouldBe(0);
            result.Snapshot.ShouldBe("");
        });
    }

    [SkippableFact]
    public async Task ASelectorThatMatchesTextOnly_CountsWhatItMatched()
    {
        await HermeticPage.WithMarkupAsync(
            fixture, "<span id=\"price\">€11.99</span><span id=\"stock\">Temporarily out of stock.</span>", async (sessionId, _) =>
        {
            var result = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId, "#price, #stock"));

            result.SelectorMatches.ShouldBe(2);
            result.RefCount.ShouldBe(0);
        });
    }

    // A browse with the same selector reads it. Listed in the page's order, and once where a match holds another across
    // the edge of a component.
    [SkippableFact]
    public async Task ASelector_NamesWhatAComponentDraws()
    {
        await HermeticPage.WithMarkupAsync(
            fixture, "<x-offers id='offers'><button class='offer'>Slotted</button></x-offers><button class='offer'>Last</button>",
            async (sessionId, _) =>
        {
            await fixture.Browser.EvaluateOnSessionAsync<int>(sessionId,
                """
                () => {
                    document.getElementById('offers').attachShadow({ mode: 'open' }).innerHTML =
                        '<button class="offer">First</button><section class="offer"><slot></slot></section>';
                    return document.body.offsetHeight;
                }
                """);

            var result = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId, ".offer"));

            result.SelectorMatches.ShouldBe(4);
            Regex.Matches(result.Snapshot.ShouldNotBeNull(), "button \"(\\w+)\"").Select(button => button.Groups[1].Value)
                .ShouldBe(["First", "Slotted", "Last"]);
        });
    }

    // Each match was walked on its own, so a control inside two of them was listed twice, the second time
    // under a new number: the ref somebody held from an earlier snapshot was gone.
    [SkippableFact]
    public async Task ASelectorMatchingOneElementInsideAnother_ListsWhatIsInThemOnce_UnderTheRefItHad()
    {
        await HermeticPage.WithMarkupAsync(fixture, "<div><div><button>Pay</button></div></div>", async (sessionId, whole) =>
        {
            var scoped = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId, "div"));

            scoped.SelectorMatches.ShouldBe(2);
            scoped.Snapshot.ShouldBe(whole);
        });
    }

    [SkippableFact]
    public async Task AnUnscopedSnapshot_CountsNoMatches()
    {
        await HermeticPage.WithMarkupAsync(fixture, "<button>Go</button>", async (sessionId, _) =>
        {
            var result = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));

            result.SelectorMatches.ShouldBeNull();
            result.RefCount.ShouldBe(1);
        });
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
        await HermeticPage.WithMarkupAsync(fixture, Shop, async (sessionId, _) =>
        {
            var result = await fixture.Browser.SnapshotAsync(
                new SnapshotRequest(sessionId, "form:has-text(\"Pay\")"));

            result.Refusal.ShouldBe(SnapshotRefusal.InvalidSelector);
            result.ErrorMessage.ShouldBeNull();
        });
    }

    // By what the page calls things, the only handle its reader has: the elements so named, each
    // under the regions it sits in, and nothing else of the page.
    [SkippableFact]
    public async Task AFind_ListsWhatIsSoNamed_UnderTheRegionsItSitsIn()
    {
        await HermeticPage.WithMarkupAsync(fixture, Shop, async (sessionId, whole) =>
        {
            var found = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId) { Find = "pay" });

            var snapshot = found.Snapshot.ShouldNotBeNull();
            snapshot.ShouldContain("form \"Checkout\"");
            SnapshotRefs.RefOf(snapshot, "Pay now").ShouldBe(SnapshotRefs.RefOf(whole, "Pay now"));
            snapshot.ShouldNotContain("Home");
            snapshot.ShouldNotContain("Card number");
            snapshot.ShouldNotContain("Newsletter");
            found.RefCount.ShouldBe(1);
        });
    }

    [SkippableFact]
    public async Task ANear_ListsTheRegionAroundTheRef_AndNothingElse()
    {
        await HermeticPage.WithMarkupAsync(fixture, Shop, async (sessionId, whole) =>
        {
            var near = await fixture.Browser.SnapshotAsync(
                new SnapshotRequest(sessionId) { Near = SnapshotRefs.RefOf(whole, "Card number") });

            var snapshot = near.Snapshot.ShouldNotBeNull();
            snapshot.ShouldStartWith("- form \"Checkout\"");
            SnapshotRefs.RefOf(snapshot, "Pay now").ShouldBe(SnapshotRefs.RefOf(whole, "Pay now"));
            snapshot.ShouldNotContain("Subscribe");
            snapshot.ShouldNotContain("Home");
        });
    }
}