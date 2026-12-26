using Domain.Contracts;
using Domain.Judgments;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// The honestly browser-dependent claims of the tab pool: real pages side by side, each holding its
// own DOM while the other is browsed. Everything here observes the pool the way the model would —
// through walls and results — never by reaching past the browser contract.
[Collection(PlaywrightCollections.IsolatedSessionsB)]
public class BrowseTabsTests(IsolatedSessionBrowserFixture fixture)
{
    // Two blank anchors chosen for being different origins, not for what they say: served by a route rather
    // than example.com and example.org, which under a loaded run took the production budget to answer, or
    // failed outright.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task TwoTabs_EachHoldTheirOwnPage_AndWhatNamesOneReachesIt()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        async Task<SnapshotResult> snapshotAsync(string? url = null) =>
            await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId, ForUrl: url));
        async Task<IReadOnlyList<FetchedImage>> fetchAsync(params string[] refs) =>
            (await fixture.Browser.FetchImagesAsync(new ImageFetchRequest(sessionId, refs))).Images;
        try
        {
            var refA = await OpenTabWithImageAsync(sessionId, HermeticPage.AnchorUrl, "First tab picture",
                """
                <h1>the first page</h1>
                <button onclick="const b = document.createElement('button');
                    b.textContent = 'clicked-on-first-tab'; document.body.appendChild(b)">Mark</button>
                """);
            var refB = await OpenTabWithImageAsync(
                sessionId, HermeticPage.OtherUrl, "Second tab picture", "<h1>the second page</h1>");

            // Both pages still answer a snapshot addressed by URL: the first was neither navigated away by
            // the second browse nor evicted.
            var first = await snapshotAsync(HermeticPage.AnchorUrl);
            first.ErrorMessage.ShouldBeNull();
            first.Url.ShouldNotBeNull().ShouldContain("hermetic-anchor");
            first.Snapshot.ShouldNotBeNull().ShouldContain("the first page");
            var second = await snapshotAsync(HermeticPage.OtherUrl);
            second.ErrorMessage.ShouldBeNull();
            second.Url.ShouldNotBeNull().ShouldContain("hermetic-other");
            second.Snapshot.ShouldNotBeNull().ShouldContain("the second page");

            // Fetching an old tab's picture makes that tab the next snapshot's.
            (await snapshotAsync()).Url.ShouldNotBeNull().ShouldContain("hermetic-other");
            await fetchAsync(refA);
            (await snapshotAsync()).Url.ShouldNotBeNull().ShouldContain("hermetic-anchor");

            // One call answers each ref from its own page.
            var fetched = await fetchAsync(refA, refB);
            fetched.Select(image => (image.Status, image.Label)).ShouldBe(
                [(ImageFetchStatus.Success, "First tab picture"), (ImageFetchStatus.Success, "Second tab picture")]);

            // An action lands on the tab its ref names, though the other is current: its DOM change shows in
            // the action's own diff.
            (await snapshotAsync()).Url.ShouldNotBeNull().ShouldContain("hermetic-other");
            var marked = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, SnapshotRefs.RefOf(first.Snapshot, "Mark"), WebActionType.Click));
            marked.Status.ShouldBe(WebActionStatus.Success, marked.ErrorMessage);
            marked.Url.ShouldNotBeNull().ShouldContain("hermetic-anchor");
            marked.Snapshot.ShouldNotBeNull().ShouldContain("clicked-on-first-tab");

            // A URL already open is loaded in its own tab: reused, not another one, so the reload restamped it
            // and the old ref answers the superseded wall. A second tab for the same URL would have left it
            // routing, and an eviction would answer closed.
            await BrowseAsync(sessionId, HermeticPage.AnchorUrl);
            var reloaded = (await fetchAsync(refA)).ShouldHaveSingleItem();
            reloaded.Status.ShouldBe(ImageFetchStatus.RefSuperseded);
            reloaded.Url.ShouldNotBeNull().ShouldContain("hermetic-anchor");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // An address that names a part of its page, asked for again, moves within the document and loads nothing. Taken
    // for a new page it killed refs whose elements stood where they were, and as a look keeps the refs it finds,
    // every snapshot after it listed the dead ones again.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task ABrowseThatOnlyMovesWithinItsPage_LeavesTheRefsThereActing()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        var part = $"{HermeticPage.AnchorUrl}#lamps";
        try
        {
            await BrowseAsync(sessionId, part);
            await HermeticPage.InjectAsync(
                fixture.Browser, sessionId, """<button id="lamps" onclick="this.textContent = 'Pressed'">Press</button>""");
            var first = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));

            await BrowseAsync(sessionId, part);

            var again = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));
            var press = SnapshotRefs.RefOf(again.Snapshot, "Press");
            press.ShouldBe(SnapshotRefs.RefOf(first.Snapshot, "Press"));
            var pressed = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, press));
            pressed.Status.ShouldBe(WebActionStatus.Success, $"{pressed.ErrorMessage} {pressed.RefUrl}");
            pressed.Snapshot.ShouldNotBeNull().ShouldContain("Pressed");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    private async Task BrowseAsync(string sessionId, string url)
    {
        await HermeticPage.EnsureRouteAsync(fixture.Browser);
        var nav = await fixture.Browser.NavigateAsync(new BrowseRequest(sessionId, url) { Caller = JudgmentCaller.None });
        nav.Status.ShouldBeOneOf(BrowseStatus.Success, BrowseStatus.Partial);
    }

    private const string OnePixelPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    // Opens (or reloads) a tab on the URL, plants one real image on it, annotates, and answers the
    // ref the page stamped for it. The evaluate/annotate calls are arrangement — the page being
    // set up — never the assertion.
    private async Task<string> OpenTabWithImageAsync(string sessionId, string url, string label, string beside)
    {
        await BrowseAsync(sessionId, url);
        await HermeticPage.InjectAsync(fixture.Browser, sessionId,
            $"""
             {beside}
             <img id="planted" src="data:image/png;base64,{OnePixelPngBase64}"
                  style="width:300px;height:300px" alt="{label}">
             """);
        await fixture.Browser.AnnotateImagesOnSessionAsync(sessionId);
        var stamped = await fixture.Browser.EvaluateOnSessionAsync<string>(
            sessionId, "() => document.getElementById('planted').getAttribute('data-img-ref') ?? ''");
        stamped.ShouldNotBeNullOrEmpty();
        return stamped;
    }
}