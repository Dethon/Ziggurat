using System.Diagnostics;
using Domain.Contracts;
using Domain.Judgments;
using Infrastructure.Clients.Browser;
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
        <button id="press">Press and hold</button>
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
          const press = document.getElementById('press');
          let down = 0;
          press.addEventListener('mousedown', () => { down = performance.now(); });
          press.addEventListener('mouseup', () => {
            said.textContent = performance.now() - down > 900 ? 'Held long enough' : 'Let go too soon';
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
            : route.FulfillAsync(new RouteFulfillOptions { ContentType = "text/html", Body = route.Request.Url.EndsWith("/movable") ? Movable : Page });

    // Key by key takes as long as the text is, and past what any one operation may take it was cut off partway,
    // the field left with half of it.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task TextTypedKeyByKey_IsTypedWhole_HoweverLongItTakes()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");
        await using var browser = new PlaywrightWebBrowser(
            browserFactory: TestPlaywright.Camoufox(fixture.WsEndpoint!), operationTimeout: TimeSpan.FromSeconds(2));
        await HermeticPage.PrepareAsync(
            browser, "typed", """<input aria-label="Notes" oninput="said.textContent = `${value.length} letters`"><p id="said"></p>""");
        var snapshot = (await browser.SnapshotAsync(new SnapshotRequest("typed"))).Snapshot.ShouldNotBeNull();

        var typed = await browser.ActionAsync(
            new WebActionRequest("typed", RefOf(snapshot, "Notes"), WebActionType.Type, new string('a', 60)));

        typed.Status.ShouldBe(WebActionStatus.Success, typed.ErrorMessage);
        typed.Snapshot.ShouldNotBeNull().ShouldContain("60 letters");
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AClickKeptDown_LastsAsLongAsAsked_OnAnElementAndAtAPoint()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync(async (sessionId, snapshot) =>
        {
            var @ref = RefOf(snapshot, "Press and hold");
            (await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, @ref)))
                .Snapshot.ShouldNotBeNull().ShouldContain("Let go too soon");

            var held = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, @ref, WebActionType.Hold, "1"));
            held.Status.ShouldBe(WebActionStatus.Success, held.ErrorMessage);
            held.Snapshot.ShouldNotBeNull().ShouldContain("Held long enough");

            await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, @ref));
            var at = await fixture.Browser.EvaluateOnSessionAsync<int[]>(sessionId,
                "() => { const r = document.getElementById('press').getBoundingClientRect(); return [Math.round(r.x + 5), Math.round(r.y + 5)]; }");
            var atAPoint = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, Action: WebActionType.Hold, Value: "1") { Point = new PagePoint(at[0], at[1]) });
            atAPoint.Snapshot.ShouldNotBeNull().ShouldContain("Held long enough");

            foreach (var never in new[] { "ages", "0", "31" })
            {
                var refused = await fixture.Browser.ActionAsync(
                    new WebActionRequest(sessionId, @ref, WebActionType.Hold, never));
                refused.Status.ShouldBe(WebActionStatus.InvalidRequest);
                refused.ErrorMessage.ShouldNotBeNull().ShouldContain(never);
            }
        });
    }

    private const string Movable =
        """
        <!doctype html><html><body style="margin:0"><p id="said" style="position:absolute;top:500px">Nothing yet</p>
        <canvas id="map" width="400" height="300" style="position:absolute;left:0;top:0"></canvas>
        <input type="range" min="0" max="100" value="50" aria-label="Volume" style="position:absolute;left:0;top:400px;width:400px;margin:0">
        <button style="position:absolute;top:3000px">Far below</button>
        <script>
          const map = document.getElementById('map'), said = document.getElementById('said');
          let from = null, moves = 0;
          map.addEventListener('mousedown', e => { from = [e.clientX, e.clientY]; moves = 0; });
          addEventListener('mousemove', () => { if (from) moves++; });
          addEventListener('mouseup', e => {
            if (from) said.textContent = `Moved by ${e.clientX - from[0]},${e.clientY - from[1]} ${moves > 3 ? 'smoothly' : 'at once'}`;
            from = null;
          });
        </script></body></html>
        """;

    // What is dragged on a map or along a slider has no ref to be dragged to.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task ADragToAPoint_MovesWhatIsUnderIt_FromAPointAndFromARef()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync(async (sessionId, snapshot) =>
        {
            var map = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, Action: WebActionType.Drag)
            { Point = new PagePoint(300, 200), EndPoint = new PagePoint(100, 150) });
            map.Status.ShouldBe(WebActionStatus.Success, map.ErrorMessage);
            map.Snapshot.ShouldNotBeNull().ShouldContain("Moved by -200,-50 smoothly");
            map.Snapshot.ShouldContain("Drag from 300,200 to 100,150");
            map.Note.ShouldNotBeNull().ShouldContain("canvas");

            var slider = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, RefOf(snapshot, "Volume"), WebActionType.Drag) { EndPoint = new PagePoint(390, 408) });
            slider.Status.ShouldBe(WebActionStatus.Success, slider.ErrorMessage);
            (await fixture.Browser.EvaluateOnSessionAsync<int>(
                sessionId, "() => Number(document.querySelector('input').value)")).ShouldBeGreaterThan(90);

            // Bringing it into view would move the screen the point was read off.
            var below = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, RefOf(snapshot, "Far below"), WebActionType.Drag) { EndPoint = new PagePoint(10, 10) });
            below.Status.ShouldBe(WebActionStatus.InvalidRequest);
            below.ErrorMessage.ShouldNotBeNull().ShouldContain("scroll");

            var outside = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, Action: WebActionType.Drag)
            { Point = new PagePoint(300, 200), EndPoint = new PagePoint(9000, 150) });
            outside.Status.ShouldBe(WebActionStatus.InvalidRequest);
            outside.ErrorMessage.ShouldNotBeNull().ShouldContain("9000");
        }, "movable");
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AFileAClickHandsOver_AKeyOnThePage_AndAScroll_AreEachAnsweredWithWhatTheyDid()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync(async (sessionId, snapshot) =>
        {
            // A link that hands over a file changed nothing on the page, and its answer said so and no more.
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

            var pressed = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, Action: WebActionType.Press, Value: "Escape"));

            pressed.Status.ShouldBe(WebActionStatus.Success, pressed.ErrorMessage);
            pressed.Snapshot.ShouldNotBeNull().ShouldContain("Closed by Escape");
            // The file was told once.
            pressed.Downloads.ShouldBeEmpty();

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

    private async Task WithPageAsync(Func<string, string, Task> test, string path = "")
    {
        await fixture.Browser.RouteOnContextAsync($"{Site}/**", ServeAsync);
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var nav = await fixture.Browser.NavigateAsync(
                new BrowseRequest(sessionId, $"{Site}/{path}") { Caller = JudgmentCaller.None });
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