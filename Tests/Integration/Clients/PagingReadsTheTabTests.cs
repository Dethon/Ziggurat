using Domain.Contracts;
using Domain.Judgments;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// Paging a page by nextOffset reads the tab that already shows it rather than loading it again: a
// reload cost four seconds a window on amazon.es (2026-12-03), and the offsets of one render were
// applied to the text of another. A browse with no offset still loads afresh.
[Collection(PlaywrightCollections.IsolatedSessionsC)]
public class PagingReadsTheTabTests(IsolatedSessionBrowserFixture fixture)
{
    private static readonly string _paragraphs = string.Concat(
        Enumerable.Range(0, 60).Select(i => $"<p>Paragraph {i:D2} of the article, long enough to fill a window.</p>"));

    [SkippableFact]
    public async Task TheNextWindow_ReadsTheOpenTabWithoutLoadingThePageAgain()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var (url, loads) = await ServeAsync();
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var first = await BrowseAsync(sessionId, url, offset: 0);
            var next = first.NextOffset.ShouldNotBeNull();

            var second = await BrowseAsync(sessionId, url, offset: next, maxLength: 100_000);

            loads().ShouldBe(1);
            second.Status.ShouldBe(BrowseStatus.Success);
            second.Content.ShouldNotBeNull().ShouldContain("Paragraph 59");
            second.Truncated.ShouldBeFalse();
            // The same render: the first window says which load it came from, and the next
            // window continues that text rather than another load's.
            (first.Content + second.Content).ShouldContain("Load 1.");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    [SkippableFact]
    public async Task ABrowseWithNoOffset_LoadsThePageAgain()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var (url, loads) = await ServeAsync();
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await BrowseAsync(sessionId, url, offset: 0);
            var again = await BrowseAsync(sessionId, url, offset: 0);

            loads().ShouldBe(2);
            again.Content.ShouldNotBeNull().ShouldContain("Load 2.");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // An offset into a page the session does not show has no tab to read: it is loaded.
    [SkippableFact]
    public async Task AnOffsetIntoAPageNotOpen_LoadsIt()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var (url, loads) = await ServeAsync();
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var result = await BrowseAsync(sessionId, url, offset: 500);

            loads().ShouldBe(1);
            result.Status.ShouldBe(BrowseStatus.Success);
            result.Content.ShouldNotBeNull().ShouldContain("Paragraph");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // A tab a click has since moved to another page no longer shows the one asked for: reading it
    // would page through the wrong document, so the page is loaded.
    [SkippableFact]
    public async Task AnOffsetIntoAPageTheTabHasLeft_LoadsItRatherThanReadingWhereTheTabWent()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var (url, loads) = await ServeAsync();
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var first = await BrowseAsync(sessionId, url, offset: 0);
            var next = first.NextOffset.ShouldNotBeNull();
            var snapshot = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId, "#elsewhere"));
            var linkRef = System.Text.RegularExpressions.Regex.Match(snapshot.Snapshot ?? "", @"\[ref=(e-\d+)\]").Groups[1].Value;
            linkRef.ShouldNotBeNullOrEmpty(snapshot.Snapshot);
            var click = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, linkRef, WaitForNavigation: true));
            click.Status.ShouldBe(WebActionStatus.Success, click.ErrorMessage);

            var second = await BrowseAsync(sessionId, url, offset: next, maxLength: 100_000);

            loads().ShouldBe(2);
            second.Content.ShouldNotBeNull().ShouldContain("Paragraph 59");
            second.Content.ShouldNotContain("Another page");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    private async Task<(string Url, Func<int> Loads)> ServeAsync()
    {
        var host = $"https://paging-{Guid.NewGuid():N}.test";
        var loads = 0;
        await fixture.Browser.RouteOnContextAsync($"{host}/**", route =>
        {
            if (route.Request.Url.EndsWith("/elsewhere"))
            {
                return route.FulfillAsync(new()
                {
                    ContentType = "text/html",
                    Body = $"<!DOCTYPE html><html><head><title>Elsewhere</title></head><body><h1>Another page</h1>{_paragraphs.Replace("Paragraph", "Another page's paragraph")}</body></html>"
                });
            }

            var load = Interlocked.Increment(ref loads);
            return route.FulfillAsync(new()
            {
                ContentType = "text/html",
                Body = $"<!DOCTYPE html><html><head><title>Article</title></head><body><article><h1>Load {load}.</h1><p><a id=\"elsewhere\" href=\"/elsewhere\">Elsewhere</a></p>{_paragraphs}</article></body></html>"
            });
        });
        return ($"{host}/article", () => Volatile.Read(ref loads));
    }

    private Task<BrowseResult> BrowseAsync(string sessionId, string url, int offset, int maxLength = 1000) =>
        fixture.Browser.NavigateAsync(new BrowseRequest(sessionId, url, MaxLength: maxLength, Offset: offset)
        {
            Caller = JudgmentCaller.None
        });
}