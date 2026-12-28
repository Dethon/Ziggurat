using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.Judgments;
using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// An action waits out the navigation its gesture started. One that never answers was waited for three
// times over, and a page that had once said it was leaving and did not kept every later action waiting
// as long.
[Collection(PlaywrightCollections.IsolatedSessionsB)]
public class StalledNavigationActionTests(IsolatedSessionBrowserFixture fixture)
{
    // Whichever gesture asked for the page: each of them waits for what it set going.
    [Trait("Category", "External")]
    [SkippableFact]
    public Task ANavigationThatNeverAnswers_IsWaitedForOnce() => SideBySide.RunAsync<(string, WebActionType, string?)>(
        [
            ("Go nowhere", WebActionType.Click, null),
            ("Go nowhere", WebActionType.Hold, "1"),
            ("Go nowhere", WebActionType.Press, "Enter"),
            ("Where to", WebActionType.Select, "nowhere")
        ],
        gesture => IsWaitedForOnceAsync(gesture.Item1, gesture.Item2, gesture.Item3));

    private async Task IsWaitedForOnceAsync(string element, WebActionType action, string? value)
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        // Counted, not timed: beside a second suite the rest of a gesture took longer than the wait itself.
        var waits = new CountedWaits();
        await StalledSite.WithPageAsync(fixture, () => { }, async (browser, sessionId, snapshot) =>
        {
            var gone = await browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, element), action, value));

            // The gesture landed: what did not answer is the page it asked for, and the answer says so.
            gone.Status.ShouldBe(WebActionStatus.Success, gone.ErrorMessage);
            gone.NavigationOccurred.ShouldBeFalse();
            gone.Note.ShouldNotBeNull().ShouldContain("has not answered");
            waits.Of(StalledSite.Deadline).ShouldBe(1);
        }, waits);
    }

    private sealed class CountedWaits : TimeProvider
    {
        private readonly ConcurrentQueue<TimeSpan> _spans = new();

        public int Of(TimeSpan span) => _spans.Count(one => one == span);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _spans.Enqueue(dueTime);
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }
}

// A site with an address that never answers and one that hands over a file, on a browser whose wait for
// the page a gesture asked for is short enough to be waited out in a test. That wait alone: with a browse's
// own load as short, opening the site failed on a loaded machine.
internal static class StalledSite
{
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(3);

    private const string Page =
        """
        <!doctype html><html><body>
        <a href="/never">Go nowhere</a>
        <select aria-label="Where to" onchange="location.href = '/never'"><option>here</option><option>nowhere</option></select>
        <button onclick="document.getElementById('said').textContent = 'Pressed'">Plain</button>
        <a id="file" href="/export">File</a>
        <p id="said"></p>
        </body></html>
        """;

    public static async Task WithPageAsync(
        IsolatedSessionBrowserFixture fixture, Action onExport, Func<PlaywrightWebBrowser, string, string, Task> test,
        TimeProvider? clock = null)
    {
        var site = $"https://stalled-{Guid.NewGuid():N}.test";
        var never = new TaskCompletionSource();
        await using var browser = new PlaywrightWebBrowser(
            browserFactory: TestPlaywright.Camoufox(fixture.WsEndpoint!), gestureNavigationDeadline: Deadline,
            gestureDeadline: CamoufoxBackend.Patience,
            clock: clock);
        await browser.RouteOnContextAsync($"{site}/**", route => new Uri(route.Request.Url).AbsolutePath switch
        {
            "/never" => never.Task,
            "/export" => Export(route, onExport),
            _ => route.FulfillAsync(new RouteFulfillOptions { ContentType = "text/html", Body = Page })
        });
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var nav = await browser.NavigateAsync(new BrowseRequest(sessionId, $"{site}/") { Caller = JudgmentCaller.None });
            nav.Status.ShouldBe(BrowseStatus.Success, nav.ErrorMessage);
            var snapshot = await browser.SnapshotAsync(new SnapshotRequest(sessionId));
            await test(browser, sessionId, snapshot.Snapshot.ShouldNotBeNull());
        }
        finally
        {
            never.TrySetResult();
            await browser.CloseSessionAsync(sessionId);
        }
    }

    private static async Task Export(IRoute route, Action onExport)
    {
        await route.FulfillAsync(new RouteFulfillOptions
        {
            ContentType = "text/csv",
            Headers = new Dictionary<string, string> { ["Content-Disposition"] = "attachment; filename=\"orders.csv\"" },
            Body = "id\n1\n"
        });
        onExport();
    }
}