using Domain.Contracts;
using Domain.Judgments;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// A widget another site embeds (a booking form, a card field, a consent box) is a document of its
// own inside a frame. The snapshot read one document and a ref was looked up in one, so everything
// in a frame was on screen and out of reach, and a browse deleted the frame before reading.
[Collection(PlaywrightCollections.IsolatedSessionsA)]
public class FramedContentTests(IsolatedSessionBrowserFixture fixture)
{
    private const string Site = "https://framing-shop.test";
    private const string Widget = "https://framed-widget.test";

    private const string Host =
        $"""
         <!doctype html><html><head><title>Restaurant</title></head><body>
         <h1>Book a table</h1>
         <button>Outside</button>
         <iframe title="Booking" src="{Widget}/form" width="400" height="200"></iframe>
         <iframe src="{Widget}/pixel" width="1" height="1"></iframe>
         </body></html>
         """;

    private const string Form =
        """
        <!doctype html><html><body>
        <label>Guests <input id="guests" type="number"></label>
        <button onclick="document.getElementById('said').textContent = 'Reserved for ' + document.getElementById('guests').value">Reserve</button>
        <div id="said"></div>
        </body></html>
        """;

    private static Task ServeAsync(IRoute route) => route.FulfillAsync(new RouteFulfillOptions
    {
        ContentType = "text/html",
        Body = new Uri(route.Request.Url) switch
        {
            { Host: "framing-shop.test" } => Host,
            { AbsolutePath: "/form" } => Form,
            _ => "<!doctype html><html><body><button>Tracker</button></body></html>"
        }
    });

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AFramesControls_AreListedUnderIt_AndActedOn()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await fixture.Browser.RouteOnContextAsync($"{Site}/**", ServeAsync);
        await fixture.Browser.RouteOnContextAsync($"{Widget}/**", ServeAsync);
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            var read = await fixture.Browser.NavigateAsync(
                new BrowseRequest(sessionId, $"{Site}/") { Caller = JudgmentCaller.None });
            read.Status.ShouldBe(BrowseStatus.Success, read.ErrorMessage);
            // The text says a frame is there, so its reader knows to look in it.
            read.Content.ShouldNotBeNull().ShouldContain("[frame \"Booking\" from framed-widget.test");

            var snapshot = await fixture.WaitForSnapshotAsync(
                sessionId, s => s.Contains("\"Reserve\""), "the booking frame's controls");

            var lines = snapshot.Split('\n').ToList();
            var frame = lines.FindIndex(l => l.TrimStart().StartsWith("- iframe \"Booking\""));
            frame.ShouldBeGreaterThanOrEqualTo(0, snapshot);
            var guests = lines.FindIndex(l => l.Contains("\"Guests\""));
            guests.ShouldBeGreaterThan(frame);
            Indent(lines[guests]).ShouldBeGreaterThan(Indent(lines[frame]));
            // A frame nobody can see is nobody's to act in.
            snapshot.ShouldNotContain("Tracker");

            var filled = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, RefOf(snapshot, "Guests"), WebActionType.Fill, "4"));
            filled.Status.ShouldBe(WebActionStatus.Success, filled.ErrorMessage);

            var reserved = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, RefOf(snapshot, "Reserve")));
            reserved.Status.ShouldBe(WebActionStatus.Success, reserved.ErrorMessage);
            reserved.NavigationOccurred.ShouldBeFalse();
            reserved.Snapshot.ShouldNotBeNull().ShouldContain("Reserved for 4");

            // One numbering across every document of the page, and a second look keeps it.
            var again = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot.ShouldNotBeNull();
            RefOf(again, "Reserve").ShouldBe(RefOf(snapshot, "Reserve"));
            RefOf(again, "Outside").ShouldBe(RefOf(snapshot, "Outside"));
            RefOf(again, "Reserve").ShouldNotBe(RefOf(again, "Outside"));
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    private static int Indent(string line) => line.Length - line.TrimStart().Length;
}