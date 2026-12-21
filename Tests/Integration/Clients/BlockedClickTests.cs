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
    [SkippableFact]
    public async Task ACoveredElement_NamesItsCover_AndTheRefsOnIt()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await HermeticPage.PrepareAsync(fixture.Browser, sessionId,
                """
                <button>Buy</button>
                <div id="veil" class="cookie-wall" style="position:fixed;inset:0;background:#0008">
                  We value your privacy <button>Accept all</button>
                </div>
                """);
            var snapshot = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot!;

            var result = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Buy")));

            result.Status.ShouldBe(WebActionStatus.Timeout);
            var message = result.ErrorMessage.ShouldNotBeNull();
            message.ShouldContain("div#veil.cookie-wall");
            message.ShouldContain("We value your privacy");
            result.Hint.ShouldNotBeNull().ShouldContain(RefOf(snapshot, "Accept all"));
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }
}

// In a lane of its own: each of these waits out a gesture's five seconds, and two in one lane are a chain.
[Collection(PlaywrightCollections.IsolatedSessionsA)]
public class DisabledClickTests(IsolatedSessionBrowserFixture fixture)
{
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task ADisabledElement_SaysSo_AndDoesNotOfferForce()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            // Disabled after the snapshot: one that lists it disabled is not pressed at all.
            await HermeticPage.PrepareAsync(fixture.Browser, sessionId, """<button id="pay">Pay</button>""");
            var snapshot = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot!;
            await fixture.Browser.EvaluateOnSessionAsync(sessionId, "() => { document.getElementById('pay').disabled = true; }");

            var result = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Pay")));

            result.Status.ShouldBe(WebActionStatus.Timeout);
            result.ErrorMessage.ShouldNotBeNull().ShouldContain("disabled");
            result.Hint.ShouldNotBeNull().ShouldNotContain("force");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }
}