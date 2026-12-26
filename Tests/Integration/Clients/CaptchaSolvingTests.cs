using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.Judgments;
using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// The paid solver is asked for what it can answer and nobody else will: a captcha of DataDome's in the place of
// a page that may be asked for again. A check that clears itself, a ban, and a page of the site's own are none.
[Collection(PlaywrightCollections.IsolatedSessionsC)]
public class CaptchaSolvingTests(IsolatedSessionBrowserFixture fixture) : IAsyncLifetime
{
    private const string Vendor = "https://geo.captcha-delivery.com";

    private readonly Solver _solver = new();
    private readonly string _site = $"https://guarded-{Guid.NewGuid():N}.test";
    private readonly string _sessionId = $"test-{Guid.NewGuid():N}";
    private int _orders;
    private PlaywrightWebBrowser? _browser;

    // What the vendor answers in a page's place: its own script, which says in a frame what it wants. The frame
    // comes a moment later, as the real one does.
    private static string Wall(string frame) =>
        $$"""
          <!doctype html><html><body><p>Please enable JS and disable any ad blocker</p>
          <script>setTimeout(() => {
              const frame = document.createElement('iframe');
              frame.src = '{{Vendor}}{{frame}}';
              document.body.appendChild(frame);
          }, 300);</script>
          <script src="https://ct.captcha-delivery.com/c.js"></script></body></html>
          """;

    private const string Shop =
        """
        <!doctype html><html><head><script src="https://js.datadome.co/tags.js"></script></head><body>
        <main><h1>Lamps</h1><p>All our lamps are in stock.</p>
        <form method="post" action="/order"><input name="lamp" value="1"><button>Order</button></form></main></body></html>
        """;

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(fixture.WsEndpoint))
        {
            return;
        }

        _browser = new PlaywrightWebBrowser(_solver, browserFactory: TestPlaywright.Camoufox(fixture.WsEndpoint));
        await _browser.EnsureInitializedAsync();
        await _browser.RouteOnContextAsync("https://*.captcha-delivery.com/**", route => AnswerAsync(route, 200, ""));
        await _browser.RouteOnContextAsync("https://js.datadome.co/**", route => AnswerAsync(route, 200, ""));
        await _browser.RouteOnContextAsync($"{_site}/**", ServeAsync);
    }

    public async Task DisposeAsync()
    {
        if (_browser is not null)
        {
            await _browser.DisposeAsync();
        }
    }

    private static Task AnswerAsync(IRoute route, int status, string body) =>
        route.FulfillAsync(new RouteFulfillOptions { Status = status, ContentType = "text/html", Body = body });

    private async Task ServeAsync(IRoute route)
    {
        var path = new Uri(route.Request.Url).AbsolutePath;
        var solved = (await route.Request.HeaderValueAsync("cookie"))?.Split("; ").Contains("datadome=solved") is true;
        if (path == "/order")
        {
            Interlocked.Increment(ref _orders);
        }

        var (status, body) = path switch
        {
            "/captcha" or "/order" when !solved => (403, Wall("/captcha/?cid=1&hash=2&t=fe")),
            "/ban" => (403, Wall("/captcha/?cid=1&t=bv")),
            "/moves" => (200, "<!doctype html><html><body><script>location.replace('/captcha')</script></body></html>"),
            "/gone" => (404, Shop.Replace("All our lamps are in stock.", "We have no such page.")),
            _ => (200, Shop)
        };
        await AnswerAsync(route, status, body);
    }

    private Task<BrowseResult> BrowseAsync(string path)
    {
        Skip.If(_browser is null, "Camoufox WebSocket endpoint unknown.");
        return _browser!.NavigateAsync(new BrowseRequest(_sessionId, $"{_site}{path}") { Caller = JudgmentCaller.None });
    }

    [SkippableFact]
    public async Task ACaptcha_IsSolvedOnce_AndThePageBehindItRead()
    {
        var read = await BrowseAsync("/captcha");

        read.Content.ShouldNotBeNull().ShouldContain("All our lamps are in stock.");
        read.Wall.ShouldBeNull();
        read.HttpStatus.ShouldBe(200);
        var asked = _solver.Asked.ShouldHaveSingleItem();
        asked.CaptchaUrl.ShouldBe($"{Vendor}/captcha/?cid=1&hash=2&t=fe");
        asked.WebsiteUrl.ShouldBe($"{_site}/captcha");
    }

    [SkippableFact]
    public async Task ACaptchaTheSolverCouldNotAnswer_IsAPersons_AndSaysWhyItStands()
    {
        _solver.Refuses = "out of credit";

        var read = await BrowseAsync("/captcha");

        read.Wall.ShouldBe(new BotWall("DataDome", BotWallKind.Person));
        read.ErrorMessage.ShouldNotBeNull().ShouldContain("out of credit");
        _solver.Asked.Count.ShouldBe(1);
    }

    // The captcha's status is not the page's answer, which would be a page that sent itself onto an error and is
    // asked for once more: the solver would be, too.
    [SkippableFact]
    public async Task ACaptchaAPageSentItselfOnto_IsNotPaidForAgainOnceItFailed()
    {
        _solver.Refuses = "out of credit";

        var read = await BrowseAsync("/moves");

        read.Wall.ShouldBe(new BotWall("DataDome", BotWallKind.Person));
        _solver.Asked.Count.ShouldBe(1);
    }

    // The vendor's own word for a visitor it will not let answer: a solve would be paid for and refused.
    [SkippableFact]
    public async Task ABan_IsNeverPaidFor()
    {
        var read = await BrowseAsync("/ban");

        read.Wall.ShouldBe(new BotWall("DataDome", BotWallKind.Refused));
        _solver.Asked.ShouldBeEmpty();
    }

    // Every page of a site it guards carries the vendor's script, its "not found" too: told as a captcha, the
    // person was handed a page that is not there.
    [SkippableFact]
    public async Task APageThatIsNotThere_OnAGuardedSite_IsNotThere()
    {
        var read = await BrowseAsync("/gone");

        read.HttpStatus.ShouldBe(404);
        read.Wall.ShouldBeNull();
        read.Content.ShouldNotBeNull().ShouldContain("We have no such page.");
        _solver.Asked.ShouldBeEmpty();
    }

    // Asking for the answer to a posted form again posts it again: a second order.
    [SkippableFact]
    public async Task ACaptchaAnActionLedTo_IsToldAndNeverSolved()
    {
        await BrowseAsync("/shop");
        var snapshot = (await _browser!.SnapshotAsync(new SnapshotRequest(_sessionId))).Snapshot;

        var ordered = await _browser.ActionAsync(new WebActionRequest(_sessionId, RefOf(snapshot, "Order")));

        ordered.Wall.ShouldBe(new BotWall("DataDome", BotWallKind.Person));
        _solver.Asked.ShouldBeEmpty();
        Volatile.Read(ref _orders).ShouldBe(1);
    }

    private sealed class Solver : ICaptchaSolver
    {
        public ConcurrentQueue<DataDomeCaptchaRequest> Asked { get; } = new();

        public string? Refuses { get; set; }

        public Task<CaptchaSolution> SolveDataDomeAsync(DataDomeCaptchaRequest request, CancellationToken ct = default)
        {
            Asked.Enqueue(request);
            return Task.FromResult(Refuses is null
                ? new CaptchaSolution(true, "datadome=solved; Max-Age=31536000; Path=/; Secure", null)
                : new CaptchaSolution(false, null, Refuses));
        }
    }
}