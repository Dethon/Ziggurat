using Domain.Contracts;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// What a field will take is said where the field is listed. A date box read as a plain "textbox",
// so the format it wants was a guess (and a wrong one fills nothing); a number's bounds, the
// pattern a postcode must match and a box that takes files were all the same line.
[Collection(PlaywrightCollections.IsolatedSessionsB)]
public class SnapshotFieldFactsTests(IsolatedSessionBrowserFixture fixture)
{
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AField_SaysWhatItTakes()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await HermeticPage.PrepareAsync(fixture.Browser, sessionId,
                """
                <label>Day <input type="date" min="2026-01-01" max="2026-12-31"></label>
                <label>Hour <input type="time"></label>
                <label>Guests <input type="number" min="1" max="10"></label>
                <label>Email <input type="email"></label>
                <label>Postcode <input type="text" pattern="\d{5}" maxlength="5"></label>
                <label>Photos <input type="file" multiple></label>
                <label>Secret <input type="password"></label>
                <label>Name <input type="text"></label>
                <button aria-haspopup="menu">Account</button>
                """);

            var snapshot = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot.ShouldNotBeNull();

            LineOf(snapshot, "Day").ShouldEndWith("[format=yyyy-mm-dd] [min=2026-01-01] [max=2026-12-31]");
            LineOf(snapshot, "Hour").ShouldEndWith("[format=hh:mm]");
            LineOf(snapshot, "Guests").ShouldEndWith("[type=number] [min=1] [max=10]");
            LineOf(snapshot, "Email").ShouldEndWith("[type=email]");
            LineOf(snapshot, "Postcode").ShouldEndWith(@"[maxlength=5] [pattern=\d{5}]");
            LineOf(snapshot, "Photos").ShouldEndWith("[type=file] [multiple]");
            LineOf(snapshot, "Secret").ShouldEndWith("[type=password]");
            LineOf(snapshot, "Name").ShouldNotContain("type=");
            LineOf(snapshot, "Account").ShouldEndWith("[opens=menu]");

            // The format it names is the one a fill is taken in.
            var filled = await fixture.Browser.ActionAsync(
                new WebActionRequest(sessionId, RefOf(snapshot, "Day"), WebActionType.Fill, "2026-03-14"));
            filled.Status.ShouldBe(WebActionStatus.Success, filled.ErrorMessage);
            filled.Snapshot.ShouldNotBeNull().ShouldContain(": 2026-03-14");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // A label written around its field names the field alone: each option of a select inside one was listed by
    // the label's words, so none of them could be told from another, and so was a link in a checkbox's label.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task ALabelAroundAField_NamesTheField_AndNothingElseInIt()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await HermeticPage.PrepareAsync(fixture.Browser, sessionId,
                """
                <label>Day <select><option value="">Pick a day</option><option>Tuesday 17:00</option><option>Thursday 10:00</option></select></label>
                <label><input type="checkbox"> I accept the <a href="#terms">terms of sale</a></label>
                """);

            var snapshot = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot.ShouldNotBeNull();

            snapshot.ShouldContain("combobox \"Day");
            snapshot.ShouldContain("option \"Pick a day\"");
            snapshot.ShouldContain("option \"Tuesday 17:00\"");
            snapshot.ShouldContain("option \"Thursday 10:00\"");
            snapshot.ShouldContain("checkbox \"I accept the terms of sale\"");
            snapshot.ShouldContain("link \"terms of sale\"");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    // Greyed out by the group it is in, with nothing on the control itself: it was listed as one to press.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AControlItsFieldsetDisables_IsListedDisabled()
    {
        Skip.IfNot(fixture.IsAvailable, "Camoufox unavailable.");

        var sessionId = $"test-{Guid.NewGuid():N}";
        try
        {
            await HermeticPage.PrepareAsync(fixture.Browser, sessionId,
                """
                <fieldset disabled>
                  <legend><label>Ship elsewhere <input type="checkbox"></label></legend>
                  <label>Street <input></label>
                  <button>Pay</button>
                </fieldset>
                <button>Back</button>
                """);

            var snapshot = (await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId))).Snapshot.ShouldNotBeNull();

            LineOf(snapshot, "Street").ShouldEndWith("[disabled]");
            LineOf(snapshot, "Pay").ShouldEndWith("[disabled]");
            LineOf(snapshot, "Back").ShouldNotContain("[disabled]");

            // The legend's own box is what opens the group, and stays in use.
            LineOf(snapshot, "Ship elsewhere").ShouldNotContain("[disabled]");
        }
        finally
        {
            await fixture.Browser.CloseSessionAsync(sessionId);
        }
    }

    private static string LineOf(string snapshot, string name) =>
        snapshot.Split('\n').FirstOrDefault(line => line.Contains($"\"{name}\"")).ShouldNotBeNull(snapshot);
}