using Domain.Contracts;
using Domain.Judgments;
using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// A session's own tab in a person's hands, against real Camoufox: nothing of the agent's reaches it meanwhile, and
// it comes back as the person left it.
[Collection(PlaywrightCollections.IsolatedSessionsC)]
public class PageHandoffBrowserTests(IsolatedSessionBrowserFixture fixture)
{
    private const string Pay =
        """
        <!doctype html><html><body style="margin:0"><h1 style="position:absolute;top:600px">Pay</h1>
        <input aria-label="Card" autocomplete="cc-number" style="position:absolute;left:0;top:0;width:100%;height:200px">
        <input aria-label="Name" style="position:absolute;left:0;top:300px;width:100%;height:200px">
        <button style="position:absolute;top:700px" onclick="document.title='x'">Go</button></body></html>
        """;

    private async Task WithPageAsync(Func<string, string, string, Task> act)
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");
        var site = $"https://pay-{Guid.NewGuid():N}.test";
        await fixture.Browser.RouteOnContextAsync($"{site}/**", route => route.FulfillAsync(
            new RouteFulfillOptions { ContentType = "text/html", Body = Pay }));
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            (await BrowseAsync(sessionId, $"{site}/pay")).Status.ShouldBe(BrowseStatus.Success);
            await act(sessionId, $"{site}/pay", $"{site}/other");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    private Task<BrowseResult> BrowseAsync(string sessionId, string url) =>
        fixture.Browser.NavigateAsync(new BrowseRequest(sessionId, url) { Caller = JudgmentCaller.None });

    private async Task<HandedPage> HandOverAsync(string sessionId, string url) =>
        (await fixture.Browser.HandOverPageAsync(sessionId, "nobody-logged-in", url)).ShouldNotBeNull();

    private async Task TypeAtAsync(string id, double y, string text)
    {
        await fixture.Browser.SendHandoffInputAsync(id, new HandoffInput.MouseDown(0.5, y));
        await fixture.Browser.SendHandoffInputAsync(id, new HandoffInput.MouseUp(0.5, y));
        await fixture.Browser.SendHandoffInputAsync(id, new HandoffInput.Text(text));
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public Task WhileItIsTheirs_NothingReachesIt_AndItComesBackAsTheyLeftIt() => WithPageAsync(async (session, url, _) =>
    {
        var before = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(session))).Snapshot;
        var handed = await HandOverAsync(session, url);
        handed.AsPerson.ShouldBeFalse();

        (await fixture.Browser.SnapshotAsync(new SnapshotRequest(session))).Refusal.ShouldBe(SnapshotRefusal.WithThePerson);
        (await fixture.Browser.ActionAsync(new WebActionRequest(session, RefOf(before, "Go")))).Status
            .ShouldBe(WebActionStatus.WithThePerson);
        (await fixture.Browser.ScreenshotAsync(new ScreenshotRequest(session))).Status.ShouldBe(ScreenshotStatus.WithThePerson);
        (await BrowseAsync(session, url)).Failure.ShouldBe(BrowseFailure.WithThePerson);
        (await fixture.Browser.HandOverPageAsync(session, "nobody-logged-in", url)).ShouldBeNull();

        await TypeAtAsync(handed.HandoffId, 0.09, "4111111111111111");
        await TypeAtAsync(handed.HandoffId, 0.37, "Fran");
        await fixture.Browser.CloseHandoffAsync(handed.HandoffId, finished: true);

        var after = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(session))).Snapshot.ShouldNotBeNull();
        after.ShouldContain("Fran");
        after.ShouldContain("(card number hidden)");
        after.ShouldNotContain("4111");
        // Read again by its address, it is not loaded again.
        (await BrowseAsync(session, url)).Status.ShouldBe(BrowseStatus.Success);
        (await fixture.Browser.SnapshotAsync(new SnapshotRequest(session))).Snapshot.ShouldNotBeNull().ShouldContain("Fran");
    });

    // The view draws the page at a phone's size and follows its events; the agent's page is as it was.
    [Trait("Category", "External")]
    [SkippableFact]
    public Task GivenBack_ItsViewIsOver_AndItIsTheSizeItWas() => WithPageAsync(async (session, url, _) =>
    {
        var own = (await fixture.Browser.ScreenshotAsync(new ScreenshotRequest(session))).Width;
        var handed = await HandOverAsync(session, url);
        var frames = 0;
        await using var view = await fixture.Browser.StreamHandoffAsync(
            handed.HandoffId, _ => Task.FromResult(Interlocked.Increment(ref frames)));
        await fixture.Browser.SendHandoffInputAsync(handed.HandoffId, new HandoffInput.Resize(390, 700));
        await Eventually.Until(() => Volatile.Read(ref frames) > 0, "the view to show the page");

        await fixture.Browser.CloseHandoffAsync(handed.HandoffId);

        var shown = Volatile.Read(ref frames);
        (await fixture.Browser.ScreenshotAsync(new ScreenshotRequest(session))).Width.ShouldBe(own);
        await Eventually.Settle();
        Volatile.Read(ref frames).ShouldBe(shown, "a frame of the agent's page went out after it was given back");
        fixture.Browser.IsHandoffOpen(handed.HandoffId).ShouldBeFalse();
    });

    // Reading on elsewhere opens tabs, and the oldest is closed at the cap: never the one a person is on.
    [Trait("Category", "External")]
    [SkippableFact]
    public Task OtherPagesOpenedMeanwhile_NeverCloseTheirs() => WithPageAsync(async (session, url, other) =>
    {
        var handed = await HandOverAsync(session, url);

        foreach (var page in Enumerable.Range(0, BrowserSessionManager.DefaultTabCap + 1))
        {
            (await BrowseAsync(session, $"{other}/{page}")).Status.ShouldBe(BrowseStatus.Success);
        }

        fixture.Browser.IsHandoffOpen(handed.HandoffId).ShouldBeTrue();
        // Left unfinished, it does not take the agent off the page it is on.
        await fixture.Browser.CloseHandoffAsync(handed.HandoffId);
        (await fixture.Browser.SnapshotAsync(new SnapshotRequest(session))).Url.ShouldNotBe(url);
    });
}