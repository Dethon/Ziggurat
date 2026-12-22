using Domain.Contracts;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// Where a page is better seen than listed, its answers say so; everywhere else they say nothing of it, or every
// task would pay for pictures that a few need.
[Collection(PlaywrightCollections.IsolatedSessionsD)]
public class PageLookTests(IsolatedSessionBrowserFixture fixture)
{
    private const string Canvas = """<canvas width="1200" height="700"></canvas>""";

    private const string Seats =
        """<svg width="1200" height="700">""" + "{0}" + "</svg>";

    private static string Of(string page) => page switch
    {
        "a canvas" => $"<h1>Map</h1>{Canvas}<button>Search</button>",
        "a map among a page's text" => """<h1>Plots</h1><p>Pick one.</p><canvas width="860" height="500"></canvas>""",
        "a map library's tiles" => """<div class="leaflet-container" style="width:1200px;height:700px"><img alt=""></div>""",
        "a map in a frame" => $"""<h1>Find us</h1><iframe style="width:1200px;height:700px" srcdoc='<body style="margin:0">{Canvas}'></iframe>""",
        "a map under a consent sheet" =>
            $"""{Canvas}<div role="dialog" style="position:fixed;inset:0;background:#fff"><button>Accept</button></div>""",
        "a plan of seats" => Seats.Replace("{0}", string.Concat(Enumerable.Range(0, 30)
            .Select(i => $"""<circle cx="{40 * i + 20}" cy="300" r="15"></circle>"""))) + "<button>Continue</button>",
        "icons without names" => string.Concat(Enumerable.Repeat("""<button><svg width="16" height="16"></svg></button>""", 4)),

        "a form" => "<form><input aria-label='Name'><button type='button'>Send</button></form>",
        "a small chart" => """<h1>Sales</h1><canvas width="300" height="150"></canvas><button>Export</button>""",
        "a drawing behind the page" =>
            $"""<div style="position:fixed;inset:0;z-index:-1">{Canvas}</div><main style="width:1900px;height:1000px;background:#fff"><button>Buy</button></main>""",
        "one icon" => "<button><svg width='16' height='16'></svg></button><button>Save</button>",
        _ => throw new ArgumentOutOfRangeException(nameof(page))
    };

    [Trait("Category", "External")]
    [SkippableTheory]
    [InlineData("a canvas", PageLookReason.Drawn)]
    [InlineData("a map among a page's text", PageLookReason.Drawn)]
    [InlineData("a map library's tiles", PageLookReason.Drawn)]
    [InlineData("a map in a frame", PageLookReason.Drawn)]
    [InlineData("a map under a consent sheet", null)]
    [InlineData("a plan of seats", PageLookReason.Drawn)]
    [InlineData("icons without names", PageLookReason.Unnamed)]
    [InlineData("a form", null)]
    [InlineData("a small chart", null)]
    [InlineData("a drawing behind the page", null)]
    [InlineData("one icon", null)]
    public async Task ASnapshot_SaysToLook_OnlyWhereMuchOfThePageIsNotInIt(string page, PageLookReason? reason)
    {
        await WithPageAsync(Of(page), async sessionId =>
        {
            var whole = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));
            (whole.Look?.Reason).ShouldBe(reason, whole.Snapshot);

            // A part of a page was asked for by somebody who knows what is in it.
            (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId) { Find = "button" })).Look.ShouldBeNull();
        });
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AClickThatChangedNothing_SaysToLook_AndOneThatDidWhatItIsForDoesNot()
    {
        const string markup =
            """
            <button>Dead</button> <button onclick="this.textContent = 'Done'">Live</button>
            <input aria-label="Name">
            """;
        await WithPageAsync(markup, async sessionId =>
        {
            var snapshot = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot!;
            async Task<PageLookReason?> actAsync(string name, WebActionType action = WebActionType.Click) =>
                (await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, name), action))).Look?.Reason;

            (await actAsync("Dead")).ShouldBe(PageLookReason.NothingChanged);
            (await actAsync("Live")).ShouldBeNull();
            // The keyboard went to the field, which is what clicking a field is for.
            (await actAsync("Name")).ShouldBeNull();
            // Nothing is promised of a pointer merely passing over.
            (await actAsync("Dead", WebActionType.Hover)).ShouldBeNull();
        });
    }

    private async Task WithPageAsync(string markup, Func<string, Task> test)
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");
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
}