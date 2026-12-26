using System.Diagnostics;
using Domain.Contracts;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// A click at a point waits until what is around it stops changing, as one on a ref does. It waited two seconds
// whatever came of it.
[Collection(PlaywrightCollections.Timing)]
public class PointGestureWaitTests(QuietBrowserFixture fixture)
{
    private const int FlatWaitMs = 2000;

    [SkippableFact]
    public async Task AClickAtAPoint_IsAnsweredOnceWhatItChangedIsStill()
    {
        await HermeticPage.WithMarkupAsync(fixture,
            """
            <section><canvas id="map" width="200" height="100" style="position:absolute;left:0;top:0"
                onclick="document.getElementById('said').textContent += ' Placed'"></canvas>
            <p id="said" style="position:absolute;top:200px"></p></section>
            """,
            async (sessionId, _) =>
        {
            var elapsed = await LatencyBudget.FastestAsync(async () =>
            {
                var watch = Stopwatch.StartNew();
                var placed = await fixture.Browser.ActionAsync(
                    new WebActionRequest(sessionId) { Point = new PagePoint(20, 20) });
                placed.Snapshot.ShouldNotBeNull().ShouldContain("Placed");
                return watch.ElapsedMilliseconds;
            }, FlatWaitMs);

            elapsed.ShouldBeLessThan(FlatWaitMs);
        });
    }
}