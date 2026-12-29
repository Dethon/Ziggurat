using Domain.Contracts;
using Infrastructure.Clients.Browser;
using Microsoft.Playwright;
using Shouldly;
using Tests.Integration.Fixtures;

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
        var waits = new CountedWaits();
        await using var browser = new PlaywrightWebBrowser(
            browserFactory: TestPlaywright.Camoufox(fixture.WsEndpoint!), clock: waits);
        await HermeticPage.WithOwnPageAsync(browser, "<p id='said'></p><button>Pay</button>", async (sessionId, _) =>
        {
            // Said once the wait has looked and is to look again: at a time of the page's own, a loaded machine began
            // the wait after it. By an answer the page is waiting for, as the tab is the wait's until it ends.
            var confirmed = new TaskCompletionSource();
            await browser.RouteOnContextAsync($"{HermeticPage.AnchorUrl}confirmation", async route =>
            {
                await confirmed.Task;
                await route.FulfillAsync(new RouteFulfillOptions { Body = "Payment confirmed" });
            });
            await browser.EvaluateOnSessionAsync(
                sessionId,
                """
                () => {
                    fetch('/confirmation').then(answer => answer.text())
                        .then(words => document.getElementById('said').textContent = words);
                }
                """);
            var waiting = browser.ActionAsync(
                new WebActionRequest(sessionId, Action: WebActionType.Wait, Value: "payment CONFIRMED"));
            await Eventually.Until(() => waits.Of(PlaywrightWebBrowser.WordsPollInterval) > 0, "the wait to be under way");
            confirmed.SetResult();
            var waited = await waiting;

            waited.Status.ShouldBe(WebActionStatus.Success, waited.ErrorMessage);
            waited.Snapshot.ShouldNotBeNull().ShouldContain("Payment confirmed");
            waited.Note.ShouldBeNull();

            // Words already there are no wait: a button's own name answered for the result still coming.
            var already = await browser.ActionAsync(
                new WebActionRequest(sessionId, Action: WebActionType.Wait, Value: "pay"));
            already.Status.ShouldBe(WebActionStatus.Success, already.ErrorMessage);
            already.Note.ShouldNotBeNull().ShouldContain("already");

            // Words that never come end the wait, said as that: the page is as the last answer left it.
            var never = await browser.ActionAsync(
                new WebActionRequest(sessionId, Action: WebActionType.Wait, Value: "Refund issued")
                {
                    WaitLimit = TimeSpan.FromSeconds(1)
                });
            never.Status.ShouldBe(WebActionStatus.Timeout);
            never.ErrorMessage.ShouldNotBeNull().ShouldContain("Refund issued");
        });
    }
}