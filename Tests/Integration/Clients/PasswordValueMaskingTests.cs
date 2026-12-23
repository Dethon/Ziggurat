using Domain.Contracts;
using Infrastructure.Clients.Browser;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Clients;

// What is typed into a password field never comes back out of a browse tool: not in a snapshot,
// not in the diff an action answers with — whoever typed it, the model, the person or the page.
[Collection(PlaywrightCollections.IsolatedSessionsD)]
public class PasswordValueMaskingTests(IsolatedSessionBrowserFixture fixture)
{
    private const string Secret = "hunter2-correct-horse";

    private const string Form =
        """
        <form>
          <label>Username <input type="text" id="user"></label>
          <label>Password <input type="password" id="pass"></label>
          <label>Confirm <input type="password" id="confirm"></label>
        </form>
        """;

    private static string RefOf(string snapshot, string name) =>
        snapshot.Split('\n').First(l => l.Contains($"\"{name}\"")).Split("[ref=")[1].Split(']')[0];

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task APasswordFilledThroughAnAction_IsMaskedInItsDiff_AndAnEmptyOneStaysEmpty()
    {
        await HermeticPage.WithMarkupAsync(fixture, Form, async (sessionId, before) =>
        {
            var filled = await fixture.Browser.ActionAsync(new WebActionRequest(
                sessionId, RefOf(before, "Password"), WebActionType.Fill, Secret));
            var user = await fixture.Browser.ActionAsync(new WebActionRequest(
                sessionId, RefOf(before, "Username"), WebActionType.Fill, "fran"));

            filled.Status.ShouldBe(WebActionStatus.Success);
            filled.Snapshot.ShouldNotBeNull().ShouldNotContain(Secret);
            filled.Snapshot.ShouldContain(AccessibilitySnapshotMask);
            // Ordinary text fields still say what they hold.
            user.Snapshot.ShouldNotBeNull().ShouldContain(": fran");

            var after = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));
            after.Snapshot.ShouldNotBeNull().ShouldNotContain(Secret);
            var confirm = after.Snapshot.Split('\n').First(l => l.Contains("\"Confirm\""));
            confirm.ShouldNotContain(AccessibilitySnapshotMask);
            confirm.ShouldNotContain(":");
        });
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task APasswordThePagesOwnScriptFilled_IsMaskedInASnapshot()
    {
        await HermeticPage.WithMarkupAsync(fixture, Form, async (sessionId, _) =>
        {
            await fixture.Browser.EvaluateOnSessionAsync(sessionId,
                $"() => {{ document.getElementById('pass').value = '{Secret}'; }}");

            var snapshot = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));

            snapshot.Snapshot.ShouldNotBeNull().ShouldNotContain(Secret);
            snapshot.Snapshot.Split('\n').First(l => l.Contains("\"Password\""))
                .ShouldContain(AccessibilitySnapshotMask);
        });
    }

    // A code is typed into a plain text box, and a password being shown is one too: the field's own word
    // for what it takes says it is a secret.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task ACodeAndAPasswordBeingShown_AreMaskedByWhatTheirFieldIsFor()
    {
        await HermeticPage.WithMarkupAsync(fixture,
                """
                <label>Code <input inputmode="numeric" autocomplete="one-time-code"></label>
                <label>CVC <input autocomplete="section-pay billing cc-csc" value="737"></label>
                <label>Shown <input type="text" autocomplete="current-password" value="hunter2-correct-horse"></label>
                <label>Postcode <input autocomplete="postal-code" value="28001"></label>
                """,
            async (sessionId, before) =>
        {
            before.ShouldNotContain("737");
            before.ShouldNotContain(Secret);
            before.ShouldContain(": 28001");
            before.Split('\n').First(l => l.Contains("\"Code\"")).ShouldNotContain("hidden");

            var filled = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, RefOf(before, "Code"), WebActionType.Fill, "482913"));

            filled.Status.ShouldBe(WebActionStatus.Success, filled.ErrorMessage);
            filled.Snapshot.ShouldNotBeNull().ShouldNotContain("482913");
            filled.Snapshot.ShouldContain(AccessibilitySnapshotService.MaskedCode);
        });
    }

    private const string AccessibilitySnapshotMask = AccessibilitySnapshotService.MaskedPassword;
}