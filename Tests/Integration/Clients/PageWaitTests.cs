using System.Diagnostics;
using Domain.Contracts;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// PageGestureTests' wait, in a lane of its own: it waits out real seconds, and beside the others it is a
// chain. An answer that takes longer than an action watches for had no way to be waited on but acting on
// something else.
[Collection(PlaywrightCollections.IsolatedSessionsD)]
public class PageWaitTests(IsolatedSessionBrowserFixture fixture)
{
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AWaitForWords_AnswersWhenThePageSaysThem()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await HermeticPage.PrepareAsync(fixture.Browser, sessionId,
                """
                <p id="said"></p>
                <button onclick="setTimeout(() => document.getElementById('said').textContent = 'Payment confirmed', 3500)">Pay</button>
                """);
            var snapshot = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot.ShouldNotBeNull();

            var paid = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Pay")));
            (paid.Snapshot ?? "").ShouldNotContain("Payment confirmed");

            var watch = Stopwatch.StartNew();
            var waited = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, Action: WebActionType.Wait, Value: "payment CONFIRMED"));
            watch.Stop();

            waited.Status.ShouldBe(WebActionStatus.Success, waited.ErrorMessage);
            waited.Snapshot.ShouldNotBeNull().ShouldContain("Payment confirmed");
            watch.Elapsed.ShouldBeLessThan(WebActionRequest.DefaultWaitLimit);
            waited.Note.ShouldBeNull();

            // Words already there are no wait: a button's own name answered for the result still coming.
            var already = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, Action: WebActionType.Wait, Value: "pay"));
            already.Status.ShouldBe(WebActionStatus.Success, already.ErrorMessage);
            already.Note.ShouldNotBeNull().ShouldContain("already");

            // Words that never come end the wait, said as that: the page is as the last answer left it.
            var never = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, Action: WebActionType.Wait, Value: "Refund issued")
                {
                    WaitLimit = TimeSpan.FromSeconds(1)
                });
            never.Status.ShouldBe(WebActionStatus.Timeout);
            never.ErrorMessage.ShouldNotBeNull().ShouldContain("Refund issued");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }
}