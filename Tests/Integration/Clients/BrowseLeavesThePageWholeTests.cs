using Domain.Contracts;
using Domain.Judgments;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// Reading a page must leave it the page it was. To get clean markdown a browse deleted every
// <style>, <svg> and <iframe> from the live document and took the src off every small picture, and
// every snapshot, action and screenshot after it ran on what was left: a rule that hid a menu was
// gone and the menu listed, a link that was only an icon had nothing left in it, an embedded
// widget was not there to act on.
[Collection(PlaywrightCollections.IsolatedSessionsA)]
public class BrowseLeavesThePageWholeTests(IsolatedSessionBrowserFixture fixture)
{
    private const string Site = "https://left-whole.test";

    private const string Page =
        """
        <!doctype html><html><head><title>Shop</title>
        <style>.menu { display: none } .cart { display: inline-block }</style>
        </head><body>
        <a class="cart" href="/cart" aria-label="Cart"><svg width="24" height="24" viewBox="0 0 24 24"><circle cx="12" cy="12" r="10"/></svg></a>
        <ul class="menu"><li><a href="/hidden">Hidden entry</a></li></ul>
        <img id="tiny" alt="tiny" width="16" height="16"
             src="data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==">
        <iframe title="widget" srcdoc="<p>Framed words</p>"></iframe>
        <p>Plain words <a id="invite" href="/invite?ref=abc&amp;utm_source=mail&amp;plan=2">Join us</a></p>
        </body></html>
        """;

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task ABrowse_ReadsCleanText_AndLeavesTheLivePageAsItWas()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await fixture.Browser.RouteOnContextAsync($"{Site}/**", route => route.FulfillAsync(
            new RouteFulfillOptions { ContentType = "text/html", Body = Page }));
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var read = await fixture.Browser.NavigateAsync(
                new BrowseRequest(sessionId, $"{Site}/") { Caller = JudgmentCaller.None });

            read.Status.ShouldBe(BrowseStatus.Success, read.ErrorMessage);
            var text = read.Content.ShouldNotBeNull();
            text.ShouldContain("Plain words");
            text.ShouldNotContain("display: none");
            text.ShouldNotContain("circle");

            var left = await fixture.Browser.EvaluateOnSessionAsync<string>(sessionId,
                """
                () => [
                    document.querySelectorAll('style').length,
                    document.querySelectorAll('svg').length,
                    document.querySelectorAll('iframe').length,
                    document.getElementById('tiny').hasAttribute('src'),
                    getComputedStyle(document.querySelector('.menu')).display,
                    document.getElementById('invite').getAttribute('href')
                ].join(' ')
                """);
            // The link a later click follows is the page's own: read without its tracking, never rewritten.
            left.ShouldBe("1 1 1 true none /invite?ref=abc&utm_source=mail&plan=2");
            text.ShouldContain("(/invite?plan=2)");

            var snapshot = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot.ShouldNotBeNull();
            snapshot.ShouldContain("link \"Cart\" [ref=");
            snapshot.ShouldNotContain("Hidden entry");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }
}