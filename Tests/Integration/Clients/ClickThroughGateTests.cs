using Domain.Contracts;
using Domain.Judgments;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// Amazon's click-through gate: in place of the page asked for, a heading and one "continue
// shopping" button in a form posting to /errors/validateCaptcha, nothing to type. Its answer
// landed the browse on the shop's home page, not back on the product (amazon.es, 2026-12-03), and
// the model had to click it and browse the product again. The browse passes it and asks again for
// the page it was given, once. Built from the shape the transcript showed (a heading, one form, one
// button) and what scrape.do describes (the answer lands on the home page); Amazon itself did not
// gate a fresh browser to probe, and no source shows the form's action, so on an Amazon storefront
// the shape alone is the gate.
[Collection(PlaywrightCollections.IsolatedSessionsE)]
public class ClickThroughGateTests(IsolatedSessionBrowserFixture fixture)
{
    private const string GatePage =
        "<!DOCTYPE html><html><head><title>Amazon.es</title></head><body>"
        + "<h4>Haz clic en el botón de abajo para seguir comprando</h4>"
        + "<form method=\"get\" action=\"/errors/validateCaptcha\">"
        + "<input type=\"hidden\" name=\"amzn\" value=\"token\"><input type=\"hidden\" name=\"amzn-r\" value=\"/\">"
        + "<input type=\"hidden\" name=\"field-keywords\" value=\"ABCDEF\">"
        + "<button type=\"submit\" class=\"a-button-text\">Seguir comprando</button></form>"
        + "<a href=\"/help\">Condiciones de Uso y Venta</a></body></html>";

    private const string HomePage =
        "<!DOCTYPE html><html><head><title>Home</title></head><body><h1>Today's deals</h1></body></html>";

    private const string ProductPage =
        "<!DOCTYPE html><html><head><title>Screen protector</title></head><body>"
        + "<h1>Screen protector</h1><p>Temporarily out of stock.</p></body></html>";

    [SkippableFact]
    public async Task AGateInFrontOfThePage_IsPassedAndThePageAskedForAgain()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var shop = new Shop(gateEveryVisit: false);
        var host = await shop.ServeAsync(fixture);
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var result = await Browse(sessionId, $"{host}/dp/X");

            var seen = $"{shop}, at {result.Url}: {result.Content}";
            result.Content.ShouldNotBeNull().ShouldContain("Temporarily out of stock.", customMessage: seen);
            result.Url.ShouldBe($"{host}/dp/X", seen);
            shop.Validations.ShouldBe(1, seen);
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // Browsing the home page itself: the gate's answer is at the address it stood at, which read as a press that did
    // nothing, and the page behind was told as the gate still standing.
    [SkippableFact]
    public async Task AGateWhoseAnswerIsAtItsOwnAddress_IsPassedToo()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var shop = new Shop(gateEveryVisit: false, gate: GatePage.Replace("<form ",
            "<form onsubmit=\"fetch('/errors/validateCaptcha').then(() => location.reload()); return false\" "));
        var host = await shop.ServeAsync(fixture);
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var result = await Browse(sessionId, $"{host}/dp/X");

            var seen = $"{shop}, at {result.Url}: {result.Content}";
            result.Content.ShouldNotBeNull().ShouldContain("Temporarily out of stock.", customMessage: seen);
            result.Wall.ShouldBeNull(seen);
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // On an Amazon storefront the shape is the gate, whatever its form asks for.
    [SkippableFact]
    public async Task OnAnAmazonStorefront_TheShapeIsTheGateWhateverItsFormPostsTo()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var shop = new Shop(gateEveryVisit: false,
            gate: GatePage.Replace("action=\"/errors/validateCaptcha\"", "action=\"../errors/continue\""));
        var host = $"https://www.amazon.es/zg-{Guid.NewGuid():N}";
        await shop.ServeAsync(fixture, host);
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var result = await Browse(sessionId, $"{host}/dp/X");

            var seen = $"{shop}, at {result.Url}, {result.Status} {result.ErrorMessage}: {result.Content}";
            result.Content.ShouldNotBeNull(seen).ShouldContain("Temporarily out of stock.", customMessage: seen);
            shop.Submissions.ShouldBe(1, seen);
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // A gate that comes back is passed once, not chased: the browse reports what it settled on.
    [SkippableFact]
    public async Task AGateThatComesBack_IsPassedOnceAndReported()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var shop = new Shop(gateEveryVisit: true);
        var host = await shop.ServeAsync(fixture);
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var result = await Browse(sessionId, $"{host}/dp/X");

            result.Content.ShouldNotBeNull().ShouldContain("seguir comprando", Case.Insensitive);
            result.Wall.ShouldBe(new BotWall("Amazon", BotWallKind.Button));
            shop.Validations.ShouldBe(1, shop.ToString());
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // A click that lands on the gate read as one that opened an ordinary page. What it was to do may not have
    // happened and the answer is the home page, so it is told, and pressing it is the model's to decide.
    [SkippableFact]
    public async Task AGateAnActionLedTo_IsToldAndNeverPressed()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var shop = new Shop(gateEveryVisit: true);
        var host = await shop.ServeAsync(fixture);
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await Browse(sessionId, $"{host}/deals");
            var snapshot = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot;

            var clicked = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, SnapshotRefs.RefOf(snapshot, "Screen protector")));

            clicked.Wall.ShouldBe(new BotWall("Amazon", BotWallKind.Button));
            clicked.Snapshot.ShouldNotBeNull().ShouldContain("Seguir comprando");
            shop.Submissions.ShouldBe(0, shop.ToString());
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // A captcha to type is not a click-through: the field stays the person's to fill.
    [SkippableFact]
    public async Task AGateAskingForTypedCharacters_IsLeftStanding()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var shop = new Shop(gateEveryVisit: true, gate: GatePage.Replace(
            "<input type=\"hidden\" name=\"field-keywords\" value=\"ABCDEF\">",
            "<img src=\"/captcha/abc.jpg\" alt=\"\"><input type=\"text\" id=\"captchacharacters\" name=\"field-keywords\">"));
        var host = await shop.ServeAsync(fixture);
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var result = await Browse(sessionId, $"{host}/dp/X");

            shop.Validations.ShouldBe(0, shop.ToString());
            result.Wall.ShouldBe(new BotWall("Amazon", BotWallKind.Person));
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // A page whose one control is a lone button in a form is not a gate unless it is that gate: a
    // newsletter's subscribe is never pressed.
    [SkippableFact]
    public async Task ALoneButtonFormElsewhere_IsNeverPressed()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var shop = new Shop(gateEveryVisit: true, gate: GatePage.Replace("/errors/validateCaptcha", "/errors/subscribe"));
        var host = await shop.ServeAsync(fixture);
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await Browse(sessionId, $"{host}/dp/X");

            shop.Submissions.ShouldBe(0, shop.ToString());
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    private Task<BrowseResult> Browse(string sessionId, string url) =>
        fixture.Browser.NavigateAsync(new BrowseRequest(sessionId, url) { Caller = JudgmentCaller.None });

    // The product is gated until the gate's form has been answered (or always); the answer lands on
    // the home page, as Amazon's did.
    private sealed class Shop(bool gateEveryVisit, string gate = GatePage)
    {
        private int _validations;
        private int _submissions;
        private int _productAsks;

        public int Validations => Volatile.Read(ref _validations);
        public int Submissions => Volatile.Read(ref _submissions);

        public override string ToString() =>
            $"{Validations} validations, {Submissions} form submissions, {Volatile.Read(ref _productAsks)} product asks";

        // A host may carry a path prefix of its own: a route on a real storefront's address is
        // scoped to a path no other case browses.
        public async Task<string> ServeAsync(IsolatedSessionBrowserFixture fixture, string? at = null)
        {
            var host = at ?? $"https://shop-{Guid.NewGuid():N}.test";
            var prefix = new Uri(host).AbsolutePath.TrimEnd('/');
            await fixture.Browser.RouteOnContextAsync($"{host}/**", route =>
            {
                var path = new Uri(route.Request.Url).AbsolutePath[prefix.Length..];
                if (path.StartsWith("/errors/"))
                {
                    Interlocked.Increment(ref _submissions);
                    if (path is "/errors/validateCaptcha" or "/errors/continue")
                    {
                        Interlocked.Increment(ref _validations);
                    }

                    return Fulfill(route, HomePage);
                }

                if (path == "/dp/X")
                {
                    Interlocked.Increment(ref _productAsks);
                    return Fulfill(route, gateEveryVisit || Validations == 0 ? gate : ProductPage);
                }

                if (path == "/deals")
                {
                    return Fulfill(route, HomePage.Replace("</body>", "<a href=\"dp/X\">Screen protector</a></body>"));
                }

                return route.FulfillAsync(new() { Status = 404, ContentType = "text/plain", Body = "" });
            });
            return host;
        }

        private static Task Fulfill(Microsoft.Playwright.IRoute route, string body) =>
            route.FulfillAsync(new() { Status = 200, ContentType = "text/html", Body = body });
    }
}