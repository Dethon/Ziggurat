using Domain.Contracts;
using Domain.Judgments;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// Paging a page by nextOffset reads the tab that already shows it rather than loading it again: a
// reload cost four seconds a window on amazon.es (2026-12-03), and the offsets of one render were
// applied to the text of another. A browse with no offset still loads afresh.
[Collection(PlaywrightCollections.IsolatedSessionsG)]
public class PagingReadsTheTabTests(IsolatedSessionBrowserFixture fixture)
{
    private static readonly string _paragraphs = string.Concat(
        Enumerable.Range(0, 60).Select(i => $"<p>Paragraph {i:D2} of the article, long enough to fill a window.</p>"));

    [SkippableFact]
    public async Task ANextWindow_ReadsTheOpenTab_AndAPageNotOpenLeftOrAskedForAnewIsLoaded()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var (url, loads) = await ServeAsync();
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            // An offset into a page the session does not show has no tab to read: it is loaded.
            var notOpen = await BrowseAsync(sessionId, url, offset: 500);
            loads().ShouldBe(1);
            notOpen.Status.ShouldBe(BrowseStatus.Success);
            notOpen.Content.ShouldNotBeNull().ShouldContain("Paragraph");

            // One with no offset loads it again, whatever the tab shows.
            var first = await BrowseAsync(sessionId, url, offset: 0);
            loads().ShouldBe(2);
            first.Content.ShouldNotBeNull().ShouldContain("Load 2.");
            var next = first.NextOffset.ShouldNotBeNull();

            // The next window is the same render's: it goes on from that text, and no load is asked for.
            var second = await BrowseAsync(sessionId, url, offset: next, maxLength: 100_000);
            loads().ShouldBe(2);
            second.Status.ShouldBe(BrowseStatus.Success);
            second.Content.ShouldNotBeNull().ShouldContain("Paragraph 59");
            second.Truncated.ShouldBeFalse();

            // A tab a click has since moved to another page no longer shows the one asked for: reading it
            // would page through the wrong document.
            var link = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId, "#elsewhere"));
            var click = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, SnapshotRefs.RefOf(link.Snapshot, "Elsewhere")));
            click.Status.ShouldBe(WebActionStatus.Success, click.ErrorMessage);

            var left = await BrowseAsync(sessionId, url, offset: next, maxLength: 100_000);
            loads().ShouldBe(3);
            left.Content.ShouldNotBeNull().ShouldContain("Paragraph 59");
            left.Content.ShouldNotContain("Another page");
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