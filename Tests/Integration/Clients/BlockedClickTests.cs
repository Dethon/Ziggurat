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
    // Each waits out the time a gesture is given, so in the browser that gives it little.
    [Trait("Category", "External")]
    [SkippableFact]
    public Task AClickThatCannotLand_SaysWhatStoppedIt() => SideBySide.RunAsync(
        ACoveredElement_NamesItsCover_AndTheRefsOnIt,
        AnElementAComponentDrewOver_NamesItsCover_AndTheRefsOnIt,
        AnElementInAShutSection_IsToldAsNotShown,
        ADisabledElement_SaysSo_AndDoesNotOfferForce);

    private Task ACoveredElement_NamesItsCover_AndTheRefsOnIt() => CoveredAsync(drawnByAComponent: false);

    private Task AnElementAComponentDrewOver_NamesItsCover_AndTheRefsOnIt() => CoveredAsync(drawnByAComponent: true);

    private async Task CoveredAsync(bool drawnByAComponent)
    {
        await HermeticPage.WithOwnPageAsync(fixture.Impatient,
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
                await fixture.Impatient.EvaluateOnSessionAsync<int>(sessionId,
                    """
                    () => {
                        const veil = document.getElementById('veil');
                        veil.attachShadow({ mode: 'open' }).innerHTML =
                            '<i style="position:absolute;inset:0"></i><p>' + veil.innerHTML + '</p>';
                        return document.body.offsetHeight;
                    }
                    """);
                snapshot = (await fixture.Impatient.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot.ShouldNotBeNull();
            }

            var result = await fixture.Impatient.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Buy")));

            result.Status.ShouldBe(WebActionStatus.Timeout);
            var message = result.ErrorMessage.ShouldNotBeNull();
            message.ShouldContain("div#veil.cookie-wall");
            message.ShouldContain("We value your privacy");
            result.Hint.ShouldNotBeNull().ShouldContain(RefOf(snapshot, "Accept all"));
        });
    }

    // Whatever lies where a shut section would be is no cover to close.
    private async Task AnElementInAShutSection_IsToldAsNotShown()
    {
        await HermeticPage.WithOwnPageAsync(fixture.Impatient,
            "<div style='height:0;overflow:hidden'><button>Buy</button></div><p>We value your privacy</p>",
            async (sessionId, snapshot) =>
        {
            var result = await fixture.Impatient.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Buy")));

            result.Status.ShouldBe(WebActionStatus.NotActionable);
            result.ErrorMessage.ShouldBe($"Element {RefOf(snapshot, "Buy")} is not shown on the page now.");
        });
    }

    private async Task ADisabledElement_SaysSo_AndDoesNotOfferForce()
    {
        // Disabled after the snapshot: one that lists it disabled is not pressed at all.
        await HermeticPage.WithOwnPageAsync(fixture.Impatient, """<button id="pay">Pay</button>""", async (sessionId, snapshot) =>
        {
            await fixture.Impatient.EvaluateOnSessionAsync(sessionId, "() => { document.getElementById('pay').disabled = true; }");

            var result = await fixture.Impatient.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Pay")));

            // Not a timeout, which says try again: nothing changes until the page lets the button be used.
            result.Status.ShouldBe(WebActionStatus.NotActionable);
            result.ErrorMessage.ShouldNotBeNull().ShouldContain("disabled");
            result.Hint.ShouldNotBeNull().ShouldNotContain("force");
        });
    }

    // Out of time is not gone: a page at work answers nothing for a while, and a browser on a loaded machine is as slow.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AnElementOfAPageTooBusyToAnswer_IsWaitedFor_AndNotSaidToBeGone()
    {
        await HermeticPage.WithMarkupAsync(fixture, "<button>Buy</button>", async (sessionId, snapshot) =>
        {
            await fixture.Browser.EvaluateOnSessionAsync(sessionId,
                """
                () => {
                    setTimeout(() => {
                        const done = Date.now() + 4000;
                        while (Date.now() < done) { }
                    }, 0);
                }
                """);

            var result = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, RefOf(snapshot, "Buy"), WebActionType.Hover));

            result.Status.ShouldBe(WebActionStatus.Success, result.ErrorMessage);
        });
    }
}