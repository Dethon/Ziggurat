using System.Text.RegularExpressions;
using Domain.Contracts;
using Domain.Judgments;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// A page an action led to is read as it stands: loading its address again asks the site for another
// page — a posted form's answer is gone by then, and on amazon.es (2026-12-09) the reload of the page
// a "buy now" click led to came back as a sign-in page, read as the order not having gone through.
// A page a browse has already read still loads afresh.
[Collection(PlaywrightCollections.IsolatedSessionsC)]
public class ReadsWhereAnActionLeftTheTabTests(IsolatedSessionBrowserFixture fixture)
{
    [SkippableFact]
    public async Task ABrowseOfThePageASubmitLedTo_ReadsItsAnswer_WithoutAskingTheSiteAgain()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var site = await ServeAsync();
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var placed = await SubmitAsync(sessionId, site);

            var read = await BrowseAsync(sessionId, placed.Url!);

            site.Requests("/placed").ShouldBe(1);
            read.Status.ShouldBe(BrowseStatus.Success);
            read.Content.ShouldNotBeNull().ShouldContain("Order placed");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // The incident's own shape: the action answered at a page that then sent itself on. What stands on the
    // tab is still what the action led to, and the address the action answered with is how it is asked for.
    [SkippableFact]
    public async Task ABrowseOfThePageTheActionAnsweredAt_ReadsWhereThatPageSentItself_WithoutAskingForEitherAgain()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var site = await ServeAsync();
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var placed = await SubmitAsync(sessionId, site);
            await SendItselfOnAsync(sessionId, "/thanks");

            var read = await BrowseAsync(sessionId, placed.Url!);

            read.Url.ShouldEndWith("/thanks");
            read.Content.ShouldNotBeNull().ShouldContain("Thank you for your order");
            site.Requests("/placed").ShouldBe(1);
            site.Requests("/thanks").ShouldBe(1);
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // The refs the action answered with name elements of the document still on screen.
    [SkippableFact]
    public async Task TheRefsTheActionAnsweredWith_StillActAfterTheRead()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var site = await ServeAsync();
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var placed = await SubmitAsync(sessionId, site);
            await BrowseAsync(sessionId, placed.Url!);

            var click = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, RefOf(placed.Snapshot, "Your orders"), WaitForNavigation: true));

            click.Status.ShouldBe(WebActionStatus.Success, click.ErrorMessage);
            click.Url.ShouldNotBeNull().ShouldEndWith("/orders");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    [SkippableFact]
    public async Task ASecondBrowseOfIt_LoadsItAfresh()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var site = await ServeAsync();
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var placed = await SubmitAsync(sessionId, site);
            await BrowseAsync(sessionId, placed.Url!);

            var again = await BrowseAsync(sessionId, placed.Url!);

            site.Requests("/placed").ShouldBe(2);
            again.Content.ShouldNotBeNull().ShouldContain("Nothing was posted");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // The tab matches the address it was first asked for, but no longer shows it: what stands there is
    // another page's text.
    [SkippableFact]
    public async Task ABrowseOfThePageTheTabLeft_LoadsIt_RatherThanReadingWhereTheTabWent()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var site = await ServeAsync();
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await SubmitAsync(sessionId, site);

            var checkout = await BrowseAsync(sessionId, $"{site.Host}/checkout");

            site.Requests("/checkout").ShouldBe(2);
            checkout.Content.ShouldNotBeNull().ShouldContain("Review your order");
            checkout.Content.ShouldNotContain("Order placed");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // Only an action leaves a page nobody has read. One a browsed page sent itself on to is not what the
    // address asked for names, and a browse that failed before reading must load on its retry.
    [SkippableFact]
    public async Task ABrowseOfAPageThatSentItselfOn_WithNoActionBetween_LoadsIt()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var site = await ServeAsync();
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await BrowseAsync(sessionId, $"{site.Host}/checkout");
            await SendItselfOnAsync(sessionId, "/orders");

            var checkout = await BrowseAsync(sessionId, $"{site.Host}/checkout");

            site.Requests("/checkout").ShouldBe(2);
            checkout.Content.ShouldNotBeNull().ShouldContain("Review your order");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // A person's tab is read in their context alone. The same address asked for without them is the
    // anonymous context's page, loaded there — and it says the site stands open as the person, so the
    // sign-in page a shop answers nobody with is not taken for the person's.
    [SkippableFact]
    public async Task ThePageAPersonsSubmitLedTo_IsReadInPlaceOnlyAsThem_AndTheAnonymousBrowseSaysSo()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var fran = $"fran-{Guid.NewGuid():N}";
        var site = await ServeAsync(fran);
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var placed = await SubmitAsync(sessionId, site, fran);
            placed.AsPerson.ShouldBeTrue();

            var anonymous = await BrowseAsync(sessionId, placed.Url!);

            anonymous.Content.ShouldNotBeNull().ShouldContain("Nothing was posted");
            anonymous.SiteOpenAsPerson.ShouldBeTrue();

            var asFran = await BrowseAsync(sessionId, placed.Url!, fran);

            asFran.Content.ShouldNotBeNull().ShouldContain("Order placed");
            asFran.SiteOpenAsPerson.ShouldBeFalse();
            site.Requests("/placed").ShouldBe(2);
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    [SkippableFact]
    public async Task AnAnonymousBrowse_OfASiteNobodyHasOpen_SaysNothingOfAPerson()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var site = await ServeAsync();
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var placed = await SubmitAsync(sessionId, site);
            placed.AsPerson.ShouldBeFalse();

            (await BrowseAsync(sessionId, $"{site.Host}/orders")).SiteOpenAsPerson.ShouldBeFalse();
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    private sealed record Site(string Host, Func<string, int> Requests);

    // /checkout posts to /placed, which answers a post with the order and anything else with nothing.
    private async Task<Site> ServeAsync(string? person = null)
    {
        var host = $"https://shop-{Guid.NewGuid():N}.test";
        var requests = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();

        Task serve(Microsoft.Playwright.IRoute route)
        {
            var path = new Uri(route.Request.Url).AbsolutePath;
            requests.AddOrUpdate(path, 1, (_, n) => n + 1);
            var body = (path, route.Request.Method) switch
            {
                ("/checkout", _) =>
                    "<h1>Review your order</h1><form method=\"post\" action=\"/placed\"><button type=\"submit\">Buy now</button></form>",
                ("/placed", "POST") => "<h1>Order placed</h1><p>Thank you.</p><a href=\"/orders\">Your orders</a>",
                ("/placed", _) => "<h1>Nothing was posted</h1>",
                ("/thanks", _) => "<h1>Thank you for your order</h1>",
                _ => "<h1>Orders</h1>"
            };
            return route.FulfillAsync(new()
            {
                ContentType = "text/html",
                Body = $"<!DOCTYPE html><html><head><title>{path}</title></head><body>{body}</body></html>"
            });
        }

        await fixture.Browser.RouteOnContextAsync($"{host}/**", serve);
        if (person is not null)
        {
            await fixture.Browser.RouteOnContextAsync($"{host}/**", serve, person);
        }

        return new Site(host, path => requests.GetValueOrDefault(path));
    }

    private async Task<WebActionResult> SubmitAsync(string sessionId, Site site, string? person = null)
    {
        await BrowseAsync(sessionId, $"{site.Host}/checkout", person);
        var snapshot = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));
        var submit = await fixture.Browser.ActionAsync(
            new WebActionRequest(sessionId, RefOf(snapshot.Snapshot, "Buy now"), WaitForNavigation: true));
        submit.Status.ShouldBe(WebActionStatus.Success, submit.ErrorMessage);
        submit.Url.ShouldNotBeNull().ShouldEndWith("/placed");
        return submit;
    }

    // The page's own script, late enough that the call starting it has left the tab where it stood; then
    // until the tab shows the new page, so the browse that follows meets a settled address.
    private async Task SendItselfOnAsync(string sessionId, string path)
    {
        await fixture.Browser.EvaluateOnSessionAsync(
            sessionId, $"setTimeout(() => {{ location.href = '{path}'; }}, 300)");
        await WaitUntilAsync(() => fixture.Browser.DescribeTabs(sessionId).Contains(path));
    }

    private static async Task WaitUntilAsync(Func<bool> met)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!met())
        {
            await Task.Delay(50, deadline.Token);
        }
    }

    private static string RefOf(string? snapshot, string name)
    {
        var found = Regex.Match(snapshot ?? "", Regex.Escape(name) + @"[^\n]*\[ref=(e-\d+)\]").Groups[1].Value;
        found.ShouldNotBeNullOrEmpty(snapshot);
        return found;
    }

    private Task<BrowseResult> BrowseAsync(string sessionId, string url, string? person = null) =>
        fixture.Browser.NavigateAsync(new BrowseRequest(sessionId, url)
        {
            Caller = JudgmentCaller.None,
            Person = person
        });
}