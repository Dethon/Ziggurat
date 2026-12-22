using Domain.Contracts;
using Domain.Judgments;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// A click that led to a new page answered with its controls alone, so what the page said (the order
// went through, the search found nothing) cost a second call every time. The answer now opens with
// what the page says.
[Collection(PlaywrightCollections.IsolatedSessionsB)]
public class NavigatedActionTextTests(IsolatedSessionBrowserFixture fixture)
{
    private const string Site = "https://navigated-text.test";

    private static Task ServeAsync(IRoute route) => route.FulfillAsync(new RouteFulfillOptions
    {
        ContentType = "text/html",
        Status = new Uri(route.Request.Url).AbsolutePath == "/pay" ? 503 : 200,
        Body = new Uri(route.Request.Url).AbsolutePath switch
        {
            "/placed" =>
                """
                <!doctype html><html><head><title>Order placed</title></head><body>
                <nav><a href="/">Sitemap</a></nav>
                <main><h1>Thank you</h1><p>Your order 4471 arrives on Tuesday.</p></main>
                </body></html>
                """,
            "/long" =>
                $"<!doctype html><html><body><h1>Terms</h1><p>{string.Join(" ", Enumerable.Repeat("Clause.", 2000))}</p></body></html>",
            _ =>
                """
                <!doctype html><html><body>
                <a href="/placed">Place order</a> <a href="/long">Terms</a> <a href="/pay">Pay</a>
                <button onclick="this.textContent='Added'">Add</button>
                </body></html>
                """
        }
    });

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AnActionThatLedToAPage_AnswersWithWhatThePageSays()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await fixture.Browser.RouteOnContextAsync($"{Site}/**", ServeAsync);
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var nav = await fixture.Browser.NavigateAsync(
                new BrowseRequest(sessionId, $"{Site}/cart") { Caller = JudgmentCaller.None });
            nav.Status.ShouldBe(BrowseStatus.Success, nav.ErrorMessage);
            var snapshot = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot.ShouldNotBeNull();

            // Where nothing was left, the diff already says what changed.
            var stayed = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Add")));
            stayed.PageText.ShouldBeNull();

            var placed = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Place order")));

            placed.NavigationOccurred.ShouldBeTrue();
            var text = placed.PageText.ShouldNotBeNull();
            text.Title.ShouldBe("Order placed");
            text.Text.ShouldContain("Your order 4471 arrives on Tuesday.");
            // The page's own part, where it names one.
            text.Text.ShouldNotContain("Sitemap");
            text.Truncated.ShouldBeFalse();
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task ALongPage_AnswersWithItsOpening_AndSaysThereIsMore()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await fixture.Browser.RouteOnContextAsync($"{Site}/**", ServeAsync);
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await fixture.Browser.NavigateAsync(
                new BrowseRequest(sessionId, $"{Site}/cart") { Caller = JudgmentCaller.None });
            var snapshot = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot.ShouldNotBeNull();

            var terms = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Terms")));

            var text = terms.PageText.ShouldNotBeNull();
            text.Text.ShouldStartWith("Terms");
            text.Text.Length.ShouldBeLessThanOrEqualTo(PageOpening.MaxLength);
            text.Truncated.ShouldBeTrue();
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // The server's refusal is a page like any other, and its words alone read as the page meant.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AnActionThatLedToAnErrorPage_SaysWhatTheServerAnswered()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await fixture.Browser.RouteOnContextAsync($"{Site}/**", ServeAsync);
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await fixture.Browser.NavigateAsync(
                new BrowseRequest(sessionId, $"{Site}/cart") { Caller = JudgmentCaller.None });
            var snapshot = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot.ShouldNotBeNull();

            var stayed = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Add")));
            stayed.HttpStatus.ShouldBeNull();

            var paid = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Pay")));
            paid.Status.ShouldBe(WebActionStatus.Success, paid.ErrorMessage);
            paid.HttpStatus.ShouldBe(503);
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }
}