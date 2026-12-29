using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.Judgments;
using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// A site whose pages may be another thing on each visit, or never answer (a null page), on a browser of its
// own whose wait for a page an action asked for can be named.
internal static class SteppedSite
{
    // After: how long the server takes over it.
    public sealed record Page(string Body, int Status = 200, TimeSpan After = default);

    // Redrawn step after step and done after half a second: what is still being drawn is seen to be, however
    // slowly a loaded machine runs it.
    public static string DrawnInSteps(string done) =>
        $$"""
          <main id="drawn"></main>
          <script>
            let steps = 0;
            const drawing = setInterval(() => {
              const drawn = document.getElementById('drawn');
              drawn.append('.');
              if (++steps < 10) return;
              clearInterval(drawing);
              drawn.innerHTML = {{System.Text.Json.JsonSerializer.Serialize(done)}};
            }, 50);
          </script>
          """;

    // The visit counted from one, and the cookies it came with.
    public delegate Page? Serve(int visit, string? cookie);

    public static async Task WithAsync(
        IsolatedSessionBrowserFixture fixture, Dictionary<string, Serve> pages,
        Func<PlaywrightWebBrowser, string, string, string, Task> test, string opens, TimeSpan? patience = null)
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");
        var site = $"https://stepped-{Guid.NewGuid():N}.test";
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var visits = new ConcurrentDictionary<string, int>();
        await using var browser = new PlaywrightWebBrowser(
            browserFactory: TestPlaywright.Camoufox(fixture.WsEndpoint!), gestureNavigationDeadline: patience,
            gestureDeadline: CamoufoxBackend.Patience, gestureGrace: CamoufoxBackend.Patience);
        await browser.RouteOnContextAsync($"{site}/**", async route =>
        {
            var path = new Uri(route.Request.Url).AbsolutePath;
            var cookie = await route.Request.HeaderValueAsync("cookie");
            var page = pages.TryGetValue(path, out var serve)
                ? serve(visits.AddOrUpdate(path, 1, (_, n) => n + 1), cookie)
                : new Page("<h1>No such page</h1>", 404);
            if (page is null)
            {
                await never.Task;
                return;
            }

            await Task.Delay(page.After);
            await route.FulfillAsync(new RouteFulfillOptions
            {
                Status = page.Status,
                ContentType = "text/html",
                Body = $"<!doctype html><html><head><title>{path}</title></head><body>{page.Body}</body></html>"
            });
        });
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var opened = await browser.NavigateAsync(
                new BrowseRequest(sessionId, $"{site}{opens}") { Caller = JudgmentCaller.None });
            opened.Status.ShouldBe(BrowseStatus.Success, opened.ErrorMessage);
            var snapshot = await browser.SnapshotAsync(new SnapshotRequest(sessionId));
            await test(browser, site, sessionId, snapshot.Snapshot.ShouldNotBeNull());
        }
        finally
        {
            never.TrySetResult();
            await browser.CloseSessionAsync(sessionId);
        }
    }
}