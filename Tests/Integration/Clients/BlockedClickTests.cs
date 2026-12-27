using Domain.Contracts;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// A click that cannot land says what stopped it. Every one answered "Operation timed out." with a
// guess about overlays, after fifteen seconds, whether the element was covered, disabled or gone
// from view; and the retry it suggested (force) is the wrong one for a button that is disabled.
[Collection(PlaywrightCollections.IsolatedSessionsD)]
public class BlockedClickTests(IsolatedSessionBrowserFixture fixture)
{
    [Trait("Category", "External")]
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACoveredElement_NamesItsCover_AndTheRefsOnIt(bool drawnByAComponent)
    {
        await HermeticPage.WithMarkupAsync(fixture,
                """
                <button>Buy</button>
                <div id="veil" class="cookie-wall" style="position:fixed;inset:0;background:#0008">
                  We value your privacy <button>Accept all</button>
                </div>
                """,
            async (sessionId, snapshot) =>
        {
            if (drawnByAComponent)
            {
                await fixture.Browser.EvaluateOnSessionAsync<int>(sessionId,
                    """
                    () => {
                        const veil = document.getElementById('veil');
                        veil.attachShadow({ mode: 'open' }).innerHTML =
                            '<i style="position:absolute;inset:0"></i><p>' + veil.innerHTML + '</p>';
                        return document.body.offsetHeight;
                    }
                    """);
                snapshot = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot.ShouldNotBeNull();
            }

            var result = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Buy")));

            result.Status.ShouldBe(WebActionStatus.Timeout);
            var message = result.ErrorMessage.ShouldNotBeNull();
            message.ShouldContain("div#veil.cookie-wall");
            message.ShouldContain("We value your privacy");
            result.Hint.ShouldNotBeNull().ShouldContain(RefOf(snapshot, "Accept all"));
        });
    }

    // Whatever lies where a shut section would be is no cover to close.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AnElementInAShutSection_IsToldAsNotShown()
    {
        await HermeticPage.WithMarkupAsync(fixture,
            "<div style='height:0;overflow:hidden'><button>Buy</button></div><p>We value your privacy</p>",
            async (sessionId, snapshot) =>
        {
            var result = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Buy")));

            result.Status.ShouldBe(WebActionStatus.NotActionable);
            result.ErrorMessage.ShouldBe($"Element {RefOf(snapshot, "Buy")} is not shown on the page now.");
        });
    }
}