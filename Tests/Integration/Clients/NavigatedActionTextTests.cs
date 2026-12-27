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
[Collection(PlaywrightCollections.IsolatedSessionsF)]
public class NavigatedActionTextTests(IsolatedSessionBrowserFixture fixture)
{
    private const string Site = "https://navigated-text.test";

    private static Task ServeAsync(IRoute route) => route.FulfillAsync(new RouteFulfillOptions
    {
        ContentType = "text/html; charset=utf-8",
        Status = new Uri(route.Request.Url).AbsolutePath == "/pay" ? 503 : 200,
        Body = new Uri(route.Request.Url).AbsolutePath switch
        {
            "/placed" =>
                """
                <!doctype html><html><head><title>Order placed</title></head><body>
                <nav><a href="/">Sitemap</a> <a href="/long">Terms</a></nav>
                <main><h1>Thank you</h1><p style="display:flex"><span>2</span><span>450 €</span></p>
                <p hidden>Your card was refused.</p><p>Your order <a href="/o/4471">4471</a> arrives on Tuesday.</p></main>
                </body></html>
                """,
            "/long" =>
                $"<!doctype html><html><body><h1>Terms</h1><p>{string.Join(" ", Enumerable.Repeat("Clause.", 2000))}</p><a href=\"/pay\">Pay</a></body></html>",
            _ =>
                """
                <!doctype html><html><body>
                <a href="/placed">Place order</a>
                <button onclick="this.textContent='Added'">Add</button>
                </body></html>
                """
        }
    });

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AnActionThatLedToAPage_AnswersWithWhatThePageSays_ALongOnesOpening_AndAnErrorsStatus()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await fixture.Browser.RouteOnContextAsync($"{Site}/**", ServeAsync);
        var sessionId = $"test-{Guid.NewGuid():N}";
        async Task<WebActionResult> pressAsync(string? snapshot, string name) =>
            await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, name)));
        try
        {
            var nav = await fixture.Browser.NavigateAsync(
                new BrowseRequest(sessionId, $"{Site}/cart") { Caller = JudgmentCaller.None });
            nav.Status.ShouldBe(BrowseStatus.Success, nav.ErrorMessage);
            var snapshot = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot;

            // Where nothing was left, the diff already says what changed.
            var stayed = await pressAsync(snapshot, "Add");
            stayed.PageText.ShouldBeNull();
            stayed.HttpStatus.ShouldBeNull();

            var placed = await pressAsync(snapshot, "Place order");
            placed.NavigationOccurred.ShouldBeTrue();
            var text = placed.PageText.ShouldNotBeNull();
            text.Title.ShouldBe("Order placed");
            // The page's own part, where it names one, read as web_browse reads it.
            text.Text.ShouldBe(
                "# Thank you\n\n2 450 €\n\n[hidden: Your card was refused.]\n\nYour order [4471](/o/4471) arrives on Tuesday.");
            var browsed = await fixture.Browser.NavigateAsync(
                new BrowseRequest(sessionId, $"{Site}/placed", Selector: "main") { Caller = JudgmentCaller.None });
            browsed.Content.ShouldBe(text.Text);
            text.Truncated.ShouldBeFalse();

            var terms = await pressAsync(placed.Snapshot, "Terms");
            var opening = terms.PageText.ShouldNotBeNull();
            opening.Text.ShouldStartWith("# Terms");
            opening.Text.Length.ShouldBeLessThanOrEqualTo(PageOpening.MaxLength);
            opening.Truncated.ShouldBeTrue();

            // The server's refusal is a page like any other, and its words alone read as the page meant.
            var paid = await pressAsync(terms.Snapshot, "Pay");
            paid.Status.ShouldBe(WebActionStatus.Success, paid.ErrorMessage);
            paid.HttpStatus.ShouldBe(503);
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }
}