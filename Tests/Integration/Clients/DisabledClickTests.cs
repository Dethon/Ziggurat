using Domain.Contracts;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// BlockedClickTests' other half, in a lane of its own: each waits out a gesture's five seconds, and two in
// one lane are a chain.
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

            // Not a timeout, which says try again: nothing changes until the page lets the button be used.
            result.Status.ShouldBe(WebActionStatus.NotActionable);
            result.ErrorMessage.ShouldNotBeNull().ShouldContain("disabled");
            result.Hint.ShouldNotBeNull().ShouldNotContain("force");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }
}