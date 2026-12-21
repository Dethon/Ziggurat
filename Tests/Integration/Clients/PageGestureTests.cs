using System.Diagnostics;
using Domain.Contracts;
using Domain.Judgments;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// What a person does to a page rather than to one thing on it. Every gesture needed a ref, so a
// menu that closes on Escape stayed open, a list that loads as it is scrolled showed its first
// screen for ever, and the only way to wait for a slow answer was to act on something else.
[Collection(PlaywrightCollections.IsolatedSessionsC)]
public class PageGestureTests(IsolatedSessionBrowserFixture fixture)
{
    private const string Site = "https://page-gestures.test";

    private const string Page =
        """
        <!doctype html><html><body>
        <style>#feed { height: 4000px } #pane { height: 200px; overflow: auto } #pane div { height: 1500px }</style>
        <p id="said"></p>
        <button>Pay</button>
        <div id="pane"><button>In the pane</button><div></div></div>
        <a href="/export">Export orders</a>
        <div id="feed"></div>
        <script>
          const said = document.getElementById('said');
          document.addEventListener('keydown', e => { if (e.key === 'Escape') said.textContent = 'Closed by Escape'; });
          addEventListener('scroll', () => {
            if (scrollY > 400 && !document.getElementById('more')) {
              const b = document.createElement('button'); b.id = 'more'; b.textContent = 'Loaded item';
              document.body.appendChild(b);
            }
          });
          document.getElementById('pane').addEventListener('scroll', e => {
            if (e.target.scrollTop > 100) said.textContent = 'Pane scrolled';
          });
        </script>
        </body></html>
        """;

    private static Task ServeAsync(IRoute route) =>
        new Uri(route.Request.Url).AbsolutePath == "/export"
            ? route.FulfillAsync(new RouteFulfillOptions
            {
                ContentType = "text/csv",
                Headers = new Dictionary<string, string> { ["Content-Disposition"] = "attachment; filename=\"orders.csv\"" },
                Body = "id,total\n1,20\n"
            })
            : route.FulfillAsync(new RouteFulfillOptions { ContentType = "text/html", Body = Page });

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AKeyPressedOnThePage_IsAnsweredWithWhatItChanged()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync(async (sessionId, snapshot) =>
        {
            var pressed = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, Action: WebActionType.Press, Value: "Escape"));

            pressed.Status.ShouldBe(WebActionStatus.Success, pressed.ErrorMessage);
            pressed.Snapshot.ShouldNotBeNull().ShouldContain("Closed by Escape");

            // A key the keyboard does not have is the caller's mistake, not the browser's failure.
            var unknown = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, Action: WebActionType.Press, Value: "Excape"));
            unknown.Status.ShouldBe(WebActionStatus.InvalidRequest);
            unknown.ErrorMessage.ShouldNotBeNull().ShouldContain("Excape");

            // On an element as on the page.
            var onElement = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, RefOf(snapshot, "Pay"), WebActionType.Press, "Return"));
            onElement.Status.ShouldBe(WebActionStatus.InvalidRequest);
            onElement.ErrorMessage.ShouldNotBeNull().ShouldContain("Return");
        });
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AScroll_IsAnsweredWithWhatItBroughtIn_AndWhereThePageStands()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync(async (sessionId, snapshot) =>
        {
            var down = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, Action: WebActionType.Scroll, Value: "down"));

            down.Status.ShouldBe(WebActionStatus.Success, down.ErrorMessage);
            var loaded = RefOf(down.Snapshot.ShouldNotBeNull(), "Loaded item");
            down.Note.ShouldNotBeNull().ShouldMatch(@"^Scrolled to \d+ of \d+ px");
            // What was on the page before it keeps its refs.
            RefOf((await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot!, "Pay")
                .ShouldBe(RefOf(snapshot, "Pay"));
            loaded.ShouldNotBe(RefOf(snapshot, "Pay"));

            var bottom = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, Action: WebActionType.Scroll, Value: "bottom"));
            bottom.Note.ShouldNotBeNull().ShouldContain("the bottom");

            // A pane that scrolls on its own is scrolled where its ref is.
            var pane = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, RefOf(snapshot, "In the pane"), WebActionType.Scroll, "down"));
            pane.Status.ShouldBe(WebActionStatus.Success, pane.ErrorMessage);
            pane.Snapshot.ShouldNotBeNull().ShouldContain("Pane scrolled");

            var sideways = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, Action: WebActionType.Scroll, Value: "sideways"));
            sideways.Status.ShouldBe(WebActionStatus.InvalidRequest);

            // An end is the page's: the refusal of one on an element does not offer it back.
            var paneEnd = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, RefOf(snapshot, "In the pane"), WebActionType.Scroll, "bottom"));
            paneEnd.Status.ShouldBe(WebActionStatus.InvalidRequest);
            paneEnd.ErrorMessage.ShouldNotBeNull().ShouldContain("down or up");
        });
    }

    // A link that hands over a file changed nothing on the page, and its answer said so and no more.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AClickThatHandsOverAFile_SaysWhichFile_AndWhereItCameFrom()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync(async (sessionId, snapshot) =>
        {
            var watch = Stopwatch.StartNew();
            var exported = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, RefOf(snapshot, "Export orders")));
            watch.Stop();

            exported.Status.ShouldBe(WebActionStatus.Success, exported.ErrorMessage);
            exported.NavigationOccurred.ShouldBeFalse();
            var file = exported.Downloads.ShouldHaveSingleItem();
            file.Filename.ShouldBe("orders.csv");
            file.Url.ShouldBe($"{Site}/export");
            // The file is where its navigation ends: waited for as a page that never came, it cost minutes.
            watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(20));

            // Told once.
            var after = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, Action: WebActionType.Press, Value: "Escape"));
            after.Downloads.ShouldBeEmpty();
        });
    }

    private async Task WithPageAsync(Func<string, string, Task> test)
    {
        await fixture.Browser.RouteOnContextAsync($"{Site}/**", ServeAsync);
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var nav = await fixture.Browser.NavigateAsync(
                new BrowseRequest(sessionId, $"{Site}/") { Caller = JudgmentCaller.None });
            nav.Status.ShouldBe(BrowseStatus.Success, nav.ErrorMessage);
            var snapshot = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));
            await test(sessionId, snapshot.Snapshot.ShouldNotBeNull());
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }
}