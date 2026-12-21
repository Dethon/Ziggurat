using Domain.Contracts;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// What an action's diff says of the page after it. The tree lists only what has a role, so words a
// page wrote into a plain element ("Card number is invalid") and the browser's own refusal of a
// form (a bubble that is in no document) both read as "no visible changes", and the model pressed
// the button again.
[Collection(PlaywrightCollections.IsolatedSessionsC)]
public class ActionDiffTests(IsolatedSessionBrowserFixture fixture)
{
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task WordsThePageWroteIntoAPlainElement_AreInTheDiff()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync(
            """
            <button onclick="document.getElementById('msg').textContent = 'Card number is invalid'">Pay</button>
            <div id="msg"></div>
            <p>Order total: 12 €</p>
            """,
            async (sessionId, snapshot) =>
            {
                var result = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Pay")));

                result.Status.ShouldBe(WebActionStatus.Success, result.ErrorMessage);
                var diff = result.Snapshot.ShouldNotBeNull();
                diff.ShouldContain("Card number is invalid");
                diff.ShouldNotContain("no visible changes");
                // What was already there is not told again.
                diff.ShouldNotContain("Order total");
            });
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AFormTheBrowserRefused_NamesTheFieldAndWhy()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync(
            """
            <form onsubmit="event.preventDefault(); document.title = 'sent'">
              <label>Email <input type="email" required></label>
              <button type="submit">Send</button>
            </form>
            """,
            async (sessionId, snapshot) =>
            {
                snapshot.ShouldNotContain("invalid");

                var result = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Send")));

                result.Status.ShouldBe(WebActionStatus.Success, result.ErrorMessage);
                var line = result.Snapshot.ShouldNotBeNull().Split('\n')
                    .FirstOrDefault(l => l.StartsWith("+ ") && l.Contains("\"Email\""))
                    .ShouldNotBeNull(result.Snapshot);
                line.ShouldContain("[invalid: ");
                line.ShouldContain(RefOf(snapshot, "Email"));
            });
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task WordsAlreadyToldAsAnElementsName_AreNotToldTwice()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync(
            """<button onclick="this.textContent = 'Added to basket'">Add</button>""",
            async (sessionId, snapshot) =>
            {
                var result = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Add")));

                var diff = result.Snapshot.ShouldNotBeNull();
                diff.Split("Added to basket").Length.ShouldBe(3, diff);
                diff.ShouldNotContain("text appeared");
            });
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AnActionThatChangedNothing_SaysSo()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync(
            """<button>Idle</button><p>Some words.</p>""",
            async (sessionId, snapshot) =>
            {
                var result = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Idle")));

                result.Snapshot.ShouldNotBeNull().ShouldContain("[no visible changes]");
            });
    }

    // A snapshot of the page an action led to has no "before" to tell words against: what the page
    // marks as its message to the reader is listed with its words.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AnAlertOrStatus_IsListedWithItsWords()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        await WithPageAsync(
            """<div role="alert">Your session has expired</div><p role="status">3 results</p>""",
            (_, snapshot) =>
            {
                snapshot.ShouldContain("alert \"Your session has expired\"");
                snapshot.ShouldContain("status \"3 results\"");
                return Task.CompletedTask;
            });
    }

    private async Task WithPageAsync(string markup, Func<string, string, Task> test)
    {
        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await HermeticPage.PrepareAsync(fixture.Browser, sessionId, markup);
            var snapshot = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));
            await test(sessionId, snapshot.Snapshot.ShouldNotBeNull());
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }
}