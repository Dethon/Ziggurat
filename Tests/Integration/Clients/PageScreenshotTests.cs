using System.Text.RegularExpressions;
using Domain.Contracts;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// web_screenshot against a real page: a viewport-sized JPEG of the current tab, a screen asked for
// by number scrolled to, and the refs a form flow is holding left standing.
[Collection(PlaywrightCollections.IsolatedSessionsD)]
public partial class PageScreenshotTests(IsolatedSessionBrowserFixture fixture)
{
    // Three and a bit screens at the fixture's 1920x1080 viewport.
    private const string TallPage = """<div style="height:3500px;background:linear-gradient(#c33,#33c)">top</div>""";

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AScreenshot_IsTheViewportAsAJpeg_AndCountsThePagesScreens()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync(TallPage, async sessionId =>
        {
            var shot = await fixture.Browser.ScreenshotAsync(new ScreenshotRequest(sessionId));

            shot.Status.ShouldBe(ScreenshotStatus.Success, shot.ErrorMessage);
            shot.MediaType.ShouldBe("image/jpeg");
            JpegSize(shot.Bytes!).ShouldBe((1920, 1080));
            shot.Url.ShouldBe(HermeticPage.AnchorUrl);
            shot.Screen.ShouldBe(1);
            shot.Screens.ShouldBe(4);
        });
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AScreenAskedFor_IsScrolledTo_AndOnePastTheEndShowsTheLast()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync(TallPage, async sessionId =>
        {
            var second = await fixture.Browser.ScreenshotAsync(new ScreenshotRequest(sessionId, Screen: 2));

            second.Screen.ShouldBe(2);
            (await fixture.Browser.EvaluateOnSessionAsync<int>(sessionId, "() => Math.round(window.scrollY)"))
                .ShouldBe(1080);

            var pastTheEnd = await fixture.Browser.ScreenshotAsync(new ScreenshotRequest(sessionId, Screen: 9));

            pastTheEnd.Status.ShouldBe(ScreenshotStatus.Success, pastTheEnd.ErrorMessage);
            pastTheEnd.Screen.ShouldBe(pastTheEnd.Screens);

            // Unasked, it shows the page where it stands, which is where the last call left it.
            var standing = await fixture.Browser.ScreenshotAsync(new ScreenshotRequest(sessionId));
            standing.Screen.ShouldBe(pastTheEnd.Screens);
        });
    }

    // A screenshot taken in the middle of a form must not cost the form its refs.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AScreenshot_LeavesTheRefsItWasTakenBetweenStanding()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync("""<button onclick="this.textContent='Pressed'">Press me</button>""", async sessionId =>
        {
            var snapshot = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));
            var buttonRef = RefPattern().Match(snapshot.Snapshot!).Value;

            await fixture.Browser.ScreenshotAsync(new ScreenshotRequest(sessionId));
            var acted = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, buttonRef));

            acted.Status.ShouldBe(WebActionStatus.Success, acted.ErrorMessage);
        });
    }

    // A picture and a snapshot were two accounts of one page with nothing joining them: which of the
    // three "Add" buttons in the list is the one in the picture's second row. A marked picture
    // carries each ref where its element is drawn.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AMarkedScreenshot_NumbersTheRefsOnScreen_AndLeavesNothingOnThePage()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        const string markup =
            """
            <button>First</button> <button>Second</button>
            <div style="height:3000px"></div>
            <button>Below the screen</button>
            """;
        await WithPageAsync(markup, async sessionId =>
        {
            await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));
            var plain = await fixture.Browser.ScreenshotAsync(new ScreenshotRequest(sessionId));

            var marked = await fixture.Browser.ScreenshotAsync(new ScreenshotRequest(sessionId) { Marked = true });

            marked.Status.ShouldBe(ScreenshotStatus.Success, marked.ErrorMessage);
            marked.Marks.ShouldBe(2);
            (marked.Width, marked.Height).ShouldBe((1920, 1080));
            marked.Bytes.ShouldNotBe(plain.Bytes);
            plain.Marks.ShouldBeNull();

            // What was drawn for the picture is gone with it: the next one is the page alone.
            (await fixture.Browser.EvaluateOnSessionAsync<int>(
                sessionId, "() => document.querySelectorAll('[data-ziggurat-marks]').length")).ShouldBe(0);
            (await fixture.Browser.ScreenshotAsync(new ScreenshotRequest(sessionId))).Bytes.ShouldBe(plain.Bytes);
        });
    }

    // A map or a drawing has nothing in it a snapshot lists: the only way to it is the place.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AClickAtAPoint_LandsThere_AndSaysWhatWasUnderIt()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        const string markup =
            """
            <p id="said"></p>
            <canvas id="map" width="400" height="300" style="position:absolute;left:100px;top:100px"
                    onclick="document.getElementById('said').textContent = 'Pinned at ' + event.clientX + ',' + event.clientY"></canvas>
            """;
        await WithPageAsync(markup, async sessionId =>
        {
            var clicked = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId) { Point = new PagePoint(300, 250) });

            clicked.Status.ShouldBe(WebActionStatus.Success, clicked.ErrorMessage);
            clicked.Snapshot.ShouldNotBeNull().ShouldContain("Pinned at 300,250");
            clicked.Note.ShouldNotBeNull().ShouldContain("canvas");

            var outside = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId) { Point = new PagePoint(5000, 250) });
            outside.Status.ShouldBe(WebActionStatus.InvalidRequest);
            outside.ErrorMessage.ShouldNotBeNull().ShouldContain("1920");
        });
    }

    // The next step goes by ref: what stands under the point is told by the number the answer gave it, though no
    // snapshot had numbered it before, and inside whatever holds it.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AClickAtAPoint_SaysTheRefOfWhatWasUnderIt()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        const string markup =
            """
            <button style="position:absolute;left:100px;top:100px;width:200px;height:100px" onclick="this.dataset.n=1"><span>Zoom in</span></button>
            <div id="host" style="position:absolute;left:100px;top:300px"></div>
            <iframe style="position:absolute;left:100px;top:500px;width:400px;height:200px;border:10px solid"
                    srcdoc="<body style='margin:0'><button style='width:200px;height:100px'>In the frame</button>"></iframe>
            <button style="position:absolute;left:600px;top:100px;width:200px;height:100px" onclick="this.remove()">Goes away</button>
            """;
        await WithPageAsync(markup, async sessionId =>
        {
            await fixture.Browser.EvaluateOnSessionAsync<bool>(sessionId,
                """
                () => {
                    document.getElementById('host').attachShadow({ mode: 'open' }).innerHTML =
                        '<button style="width:200px;height:100px"><span>In the shadow</span></button>';
                    return true;
                }
                """);
            async Task<string> noteAtAsync(int x, int y) => (await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId) { Point = new PagePoint(x, y) })).Note.ShouldNotBeNull();

            var notes = new[] { await noteAtAsync(200, 150), await noteAtAsync(200, 350), await noteAtAsync(200, 550) };
            var gone = await noteAtAsync(700, 150);

            var snapshot = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot!;
            foreach (var (note, name) in notes.Zip(["Zoom in", "In the shadow", "In the frame"]))
            {
                note.ShouldContain($"{SnapshotRefs.RefOf(snapshot, name)}, a button saying \"{name}\"");
            }

            gone.ShouldContain("Goes away");
        });
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task ASessionWithNoPage_IsNotFound()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var shot = await fixture.Browser.ScreenshotAsync(new ScreenshotRequest($"test-{Guid.NewGuid():N}"));

        shot.Status.ShouldBe(ScreenshotStatus.SessionNotFound);
    }

    private async Task WithPageAsync(string markup, Func<string, Task> test)
    {
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await HermeticPage.PrepareAsync(fixture.Browser, sessionId, markup);
            await test(sessionId);
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // A baseline or progressive frame header carries the picture's size: marker, length, precision,
    // then height and width, big-endian. Walked segment by segment, because a table's bytes before
    // it can spell a frame marker too.
    private static (int Width, int Height) JpegSize(byte[] jpeg)
    {
        var at = 2;
        while (jpeg[at + 1] is not (0xC0 or 0xC2))
        {
            at += 2 + ((jpeg[at + 2] << 8) | jpeg[at + 3]);
        }

        return ((jpeg[at + 7] << 8) | jpeg[at + 8], (jpeg[at + 5] << 8) | jpeg[at + 6]);
    }

    [GeneratedRegex(@"\be-\d+\b")]
    private static partial Regex RefPattern();
}