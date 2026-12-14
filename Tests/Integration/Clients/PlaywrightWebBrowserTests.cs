using Domain.Contracts;
using Domain.Judgments;
using Infrastructure.Clients.Browser;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// A browse session over its life, and sessions browsing at once, on routed pages (HermeticPage): these
// browsed example.com, Wikipedia and Reddit, which made a bare run lean on third parties for blank
// pages and read a slow one as the browser failing.
[Collection(PlaywrightCollections.SharedBrowser)]
public class PlaywrightWebBrowserTests(PlaywrightWebBrowserFixture fixture) : IAsyncLifetime
{
    public async Task InitializeAsync()
    {
        // Clear cookies between tests to ensure isolation
        await fixture.ClearContextStateAsync();
        await HermeticPage.EnsureRouteAsync(fixture.Browser);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static string NewSessionId() => $"test-{Guid.NewGuid():N}";

    private Task<BrowseResult> BrowseAsync(string sessionId, string url) =>
        fixture.Browser.NavigateAsync(new BrowseRequest(sessionId, url, MaxLength: 5000) { Caller = JudgmentCaller.None });

    // Every web_action call in four weeks of production failed at almost exactly 15.0s — the
    // operation timeout — because an unresolvable ref was waited on as if it were merely slow. A ref
    // that is not on the page is stale, so the wait cannot succeed no matter how long it runs; the
    // agent needs to be told to re-snapshot, quickly, rather than after a 15-second silence.
    [SkippableFact]
    public async Task ActionAsync_WithStaleRef_FailsFastWithRefreshHint()
    {
        Skip.IfNot(fixture.IsAvailable, $"Playwright not available: {fixture.InitializationError}");

        var sessionId = NewSessionId();
        try
        {
            (await BrowseAsync(sessionId, HermeticPage.AnchorUrl)).Status.ShouldBe(BrowseStatus.Success);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = await fixture.Browser.ActionAsync(new WebActionRequest(
                SessionId: sessionId, Ref: "e9999", Action: WebActionType.Click));
            sw.Stop();

            result.Status.ShouldBe(WebActionStatus.ElementNotFound);
            result.ErrorMessage.ShouldNotBeNull().ShouldContain("web_snapshot");
            // Short of the operation timeout it used to wait out, which is the claim. The ref's own wait
            // is two seconds, and beside a second suite the call around it took 6.2: a bound of six
            // measured the machine.
            sw.ElapsedMilliseconds.ShouldBeLessThan(PlaywrightWebBrowser.DefaultOperationTimeoutMs);
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // A session keeps what it browsed across calls, says where it is, moves on to another site, and
    // once closed is gone.
    [SkippableFact]
    public async Task ASession_BrowsesOn_SaysWhereItIs_AndIsGoneOnceClosed()
    {
        Skip.IfNot(fixture.IsAvailable, $"Playwright not available: {fixture.InitializationError}");

        var sessionId = NewSessionId();
        try
        {
            var first = await BrowseAsync(sessionId, HermeticPage.AnchorUrl);
            first.Status.ShouldBe(BrowseStatus.Success);
            first.SessionId.ShouldBe(sessionId);
            first.Title.ShouldBe("anchor");

            var current = await fixture.Browser.GetCurrentPageAsync(sessionId);
            current.Status.ShouldBe(BrowseStatus.Success);
            current.Url.ShouldNotBeNull().ShouldContain("hermetic-anchor.test");

            (await BrowseAsync(sessionId, HermeticPage.OtherUrl)).Status.ShouldBe(BrowseStatus.Success);
            (await fixture.Browser.GetCurrentPageAsync(sessionId)).Url.ShouldNotBeNull().ShouldContain("hermetic-other.test");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }

        (await fixture.Browser.GetCurrentPageAsync(sessionId)).Status.ShouldBe(BrowseStatus.SessionNotFound);
    }

    // A name that resolves nowhere (.invalid never does) is an error, not a hang or an empty page.
    [SkippableFact]
    public async Task NavigateAsync_WithNonexistentDomain_ReturnsError()
    {
        Skip.IfNot(fixture.IsAvailable, $"Playwright not available: {fixture.InitializationError}");

        var sessionId = NewSessionId();
        try
        {
            var result = await BrowseAsync(sessionId, "https://nothing-answers-here.invalid/");

            result.Status.ShouldBe(BrowseStatus.Error);
            result.ErrorMessage.ShouldNotBeNullOrEmpty();
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // Sessions browsing, snapshotting and acting at once stay each other's strangers: each lands on its
    // own page, snapshots its own, and acts on its own ref.
    [SkippableFact]
    public async Task ParallelSessions_BrowseSnapshotAndAct_EachOnItsOwnPage()
    {
        Skip.IfNot(fixture.IsAvailable, $"Playwright not available: {fixture.InitializationError}");

        var sessions = Enumerable.Range(0, 4).Select(_ => NewSessionId()).ToList();
        string[] urls = [HermeticPage.AnchorUrl, HermeticPage.OtherUrl, HermeticPage.AnchorUrl + "b", HermeticPage.OtherUrl + "c"];
        try
        {
            var browsed = await Task.WhenAll(sessions.Select((sid, i) => BrowseAsync(sid, urls[i])));
            browsed.ShouldAllBe(r => r.Status == BrowseStatus.Success);
            await Task.WhenAll(sessions.Select((sid, i) => HermeticPage.InjectAsync(
                fixture.Browser, sid, $"<h1>Page {i}</h1><button>Press {i}</button>")));

            var snapshots = await Task.WhenAll(sessions.Select(sid => fixture.Browser.SnapshotAsync(new SnapshotRequest(sid))));
            var acted = await Task.WhenAll(sessions.Select((sid, i) =>
            {
                var buttonRef = System.Text.RegularExpressions.Regex
                    .Match(snapshots[i].Snapshot!, @"button ""Press \d"" \[ref=(e-\d+)\]").Groups[1].Value;
                return fixture.Browser.ActionAsync(new WebActionRequest(sid, buttonRef, WebActionType.Hover));
            }));
            var pages = await Task.WhenAll(sessions.Select(sid => fixture.Browser.GetCurrentPageAsync(sid)));

            for (var i = 0; i < sessions.Count; i++)
            {
                browsed[i].SessionId.ShouldBe(sessions[i]);
                browsed[i].Url.ShouldBe(urls[i]);
                snapshots[i].Snapshot.ShouldNotBeNull().ShouldContain($"Press {i}");
                acted[i].Status.ShouldBe(WebActionStatus.Success, acted[i].ErrorMessage);
                acted[i].SessionId.ShouldBe(sessions[i]);
                pages[i].Url.ShouldBe(urls[i]);
                pages[i].Content.ShouldNotBeNull().ShouldContain($"Page {i}");
            }
        }
        finally
        {
            await Task.WhenAll(sessions.Select(sid => fixture.Browser.CloseSessionAsync(sid)));
        }
    }
}