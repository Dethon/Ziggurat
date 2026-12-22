using System.Text.RegularExpressions;
using Domain.Contracts;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// A page's own dialogs through a real browser: a question is cancelled and told until the action says
// yes, and a notice is told. Every one was once accepted unseen and reported nowhere.
[Collection(PlaywrightCollections.IsolatedSessionsC)]
public class PageDialogTests(IsolatedSessionBrowserFixture fixture)
{
    private const string Markup =
        """
        <button id="del" onclick="if (confirm('Delete 3 files?')) this.textContent = 'Deleted'">Delete</button>
        <button id="save" onclick="alert('Saved.'); this.textContent = 'Kept'">Save</button>
        <button id="name" onclick="this.textContent = 'Named ' + prompt('Name it')">Name</button>
        """;

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AConfirm_IsCancelledAndTold_UntilTheActionSaysYes()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await HermeticPage.PrepareAsync(fixture.Browser, sessionId, Markup);
            var snapshot = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot!;
            var delete = RefOf(snapshot, "Delete");

            var asked = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, delete));

            asked.Status.ShouldBe(WebActionStatus.Success, asked.ErrorMessage);
            asked.Dialogs.ShouldBe([new PageDialog("confirm", "Delete 3 files?", Accepted: false)]);
            asked.Snapshot.ShouldNotBeNull().ShouldNotContain("Deleted");

            var agreed = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, delete) { AcceptDialog = true });

            agreed.Dialogs.ShouldBe([new PageDialog("confirm", "Delete 3 files?", Accepted: true)]);
            agreed.Snapshot.ShouldNotBeNull().ShouldContain("Deleted");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AnAlert_IsTold_AndAPromptAcceptedIsGivenTheValue()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await HermeticPage.PrepareAsync(fixture.Browser, sessionId, Markup);
            var snapshot = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot!;

            var saved = await fixture.Browser.ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, "Save")));
            saved.Dialogs.ShouldBe([new PageDialog("alert", "Saved.", Accepted: true)]);
            saved.Snapshot.ShouldNotBeNull().ShouldContain("Kept");

            var named = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, RefOf(snapshot, "Name"), Value: "Receipts") { AcceptDialog = true });
            named.Dialogs.ShouldBe([new PageDialog("prompt", "Name it", Accepted: true)]);
            named.Snapshot.ShouldNotBeNull().ShouldContain("Named Receipts");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }
}