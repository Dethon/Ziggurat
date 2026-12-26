using Domain.Contracts;
using Domain.Judgments;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// A check against programs read as the page: "Just a moment" came back as an article's content, a captcha as
// a 403, and a click that led to one as a page like any other.
[Collection(PlaywrightCollections.IsolatedSessionsC)]
public class BotWallBrowseTests(IsolatedSessionBrowserFixture fixture)
{
    // Clears itself, as Cloudflare's does: its script runs, and the same address then answers with the page.
    private const string Clearing =
        """
        <!doctype html><html><head><title>Just a moment...</title></head><body><h1>Checking</h1>
        <script>window._cf_chl_opt = { cType: 'managed' };
        setTimeout(() => { document.cookie = 'cf_clearance=1; path=/'; location.reload(); }, 1500);</script>
        </body></html>
        """;

    private const string Captcha =
        "<!doctype html><html><body><h1>Press &amp; Hold</h1><div id=\"px-captcha\" style=\"width:200px;height:60px\"></div></body></html>";

    private const string Blocked =
        "<!doctype html><html><body><h1>Sorry, you have been blocked</h1><p>Cloudflare Ray ID: 1</p></body></html>";

    // A page that answered fine and carries the vendor's script, as every page of a site it protects does.
    private const string Shop =
        """
        <!doctype html><html><head><script>window.datadome = {};</script></head><body>
        <main><h1>Lamps</h1><p>All our lamps are in stock.</p></main><a href="/blocked">Checkout</a></body></html>
        """;

    private static async Task ServeAsync(IRoute route)
    {
        var path = new Uri(route.Request.Url).AbsolutePath;
        var cleared = (await route.Request.HeaderValueAsync("cookie"))?.Contains("cf_clearance") is true;
        var (status, body) = path switch
        {
            "/clearing" when !cleared => (403, Clearing),
            "/captcha" => (403, Captcha),
            "/blocked" => (403, Blocked),
            _ => (200, Shop)
        };
        await route.FulfillAsync(new RouteFulfillOptions { Status = status, ContentType = "text/html", Body = body });
    }

    private async Task WithSiteAsync(Func<string, string, Task> act)
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");
        var site = $"https://wall-{Guid.NewGuid():N}.test";
        await fixture.Browser.RouteOnContextAsync($"{site}/**", ServeAsync);
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await act(site, sessionId);
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    private Task<BrowseResult> BrowseAsync(string sessionId, string url) =>
        fixture.Browser.NavigateAsync(new BrowseRequest(sessionId, url) { Caller = JudgmentCaller.None });

    [Trait("Category", "External")]
    [SkippableFact]
    public Task ACheckThatClearsItself_IsWaitedOut_AndThePageBehindItRead() => WithSiteAsync(async (site, sessionId) =>
    {
        var read = await BrowseAsync(sessionId, $"{site}/clearing");

        read.Wall.ShouldBeNull();
        read.Content.ShouldNotBeNull().ShouldContain("All our lamps are in stock.");
        read.HttpStatus.ShouldBe(200);
    });

    [Trait("Category", "External")]
    [SkippableFact]
    public Task ACaptcha_IsToldAsAPersons() => WithSiteAsync(async (site, sessionId) =>
        (await BrowseAsync(sessionId, $"{site}/captcha")).Wall.ShouldBe(new BotWall("HUMAN", BotWallKind.Person)));

    // A browse that moves within the page open is given no answer by the server, and the vendor's script on a page
    // that answered fine was taken for its captcha.
    [Trait("Category", "External")]
    [SkippableFact]
    public Task APartOfAProtectedPage_AskedForAgain_IsNoCaptcha() => WithSiteAsync(async (site, sessionId) =>
    {
        (await BrowseAsync(sessionId, $"{site}/shop#lamps")).Status.ShouldBe(BrowseStatus.Success);

        var again = await BrowseAsync(sessionId, $"{site}/shop#lamps");

        again.Status.ShouldBe(BrowseStatus.Success, again.ErrorMessage);
        again.Content.ShouldNotBeNull().ShouldContain("All our lamps are in stock.");
    });

    [Trait("Category", "External")]
    [SkippableFact]
    public Task AnActionThatLedToARefusal_SaysSo() => WithSiteAsync(async (site, sessionId) =>
    {
        // Its script on a page that answered fine is no captcha.
        var shop = await BrowseAsync(sessionId, $"{site}/shop");
        shop.Status.ShouldBe(BrowseStatus.Success, shop.ErrorMessage);
        shop.Content.ShouldNotBeNull().ShouldContain("All our lamps are in stock.");

        var snapshot = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot;
        var clicked = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Checkout")));

        clicked.Wall.ShouldBe(new BotWall("Cloudflare", BotWallKind.Refused));
        clicked.HttpStatus.ShouldBe(403);
    });
}