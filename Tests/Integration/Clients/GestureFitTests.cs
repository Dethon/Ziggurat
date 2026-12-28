using Domain.Contracts;
using Infrastructure.Clients.Browser;
using Shouldly;
using Tests.Integration.Fixtures;
using static Tests.Integration.Clients.SnapshotRefs;

namespace Tests.Integration.Clients;

// A gesture its control does not take fails the same however often it is tried, and each of these answered "try again"
// or that the page was slow.
[Collection(PlaywrightCollections.IsolatedSessionsG)]
public class GestureFitTests(IsolatedSessionBrowserFixture fixture)
{
    private const string Form =
        """
        <a href="#sizes">Size guide</a>
        <button>Pay now</button>
        <div role="combobox" tabindex="0" aria-label="Colour">Pick one</div>
        <input role="combobox" aria-label="City">
        <label><input type="checkbox"> Gift wrap</label>
        <input type="radio" aria-label="Express">
        <input type="file" aria-label="Receipt">
        <input type="number" aria-label="Quantity" value="1">
        <input type="date" aria-label="Arrival">
        <input type="range" aria-label="Budget" min="0" max="50" value="10">
        <input aria-label="Day" readonly value="Monday">
        <input aria-label="Name">
        <input role="button" aria-label="Guests">
        <div contenteditable="true" role="button" aria-label="Note"></div>
        <div lang="es"><input type="number" aria-label="Precio" step="any"></div>
        <input type="time" aria-label="Hour">
        <input type="datetime-local" aria-label="Moment">
        <input type="color" aria-label="Paint">
        <select aria-label="Size"><option value="">Pick a size</option><option value="s">Small  one</option>
          <option value="m" disabled>Medium</option><option value="l">Large</option></select>
        """;

    private sealed record Misfit(string Control, WebActionType Action, string? Value, WebActionStatus Status, string Said, string Hinted);

    private static readonly IReadOnlyList<Misfit> _refused =
    [
        new("Size guide", WebActionType.Select, "Small", WebActionStatus.InvalidRequest, "is a link", "Click it"),
        new("Colour", WebActionType.Select, "Red", WebActionStatus.InvalidRequest, "is no <select>", "click the option"),
        new("City", WebActionType.Select, "Madrid", WebActionStatus.InvalidRequest, "is no <select>", "Type into it"),
        new("Pay now", WebActionType.Fill, "yes", WebActionStatus.InvalidRequest, "is a button", "Click it"),
        new("Pay now", WebActionType.Clear, null, WebActionStatus.InvalidRequest, "is a button", "Click it"),
        new("Gift wrap", WebActionType.Fill, "true", WebActionStatus.InvalidRequest, "is a checkbox", "Click it"),
        new("Express", WebActionType.Type, "true", WebActionStatus.InvalidRequest, "is a radio button", "Click it"),
        new("Receipt", WebActionType.Fill, "/web/a.pdf", WebActionStatus.InvalidRequest, "takes a file", "upload"),
        new("Size", WebActionType.Fill, "Large", WebActionStatus.InvalidRequest, "is a <select>", "Large"),
        new("Quantity", WebActionType.Fill, "two boxes", WebActionStatus.InvalidRequest, "takes a number", "decimals"),
        new("Quantity", WebActionType.Type, "two boxes", WebActionStatus.InvalidRequest, "takes a number", "decimals"),
        new("Quantity", WebActionType.Type, "12,5", WebActionStatus.InvalidRequest, "takes a number", "decimals"),
        new("Paint", WebActionType.Type, "orange", WebActionStatus.InvalidRequest, "takes a colour", "#ff8800"),
        new("Precio", WebActionType.Fill, "12,5", WebActionStatus.InvalidRequest, "takes a number", "decimals"),
        new("Arrival", WebActionType.Fill, "27/12/2026", WebActionStatus.InvalidRequest, "takes a date", "2026-01-31"),
        new("Budget", WebActionType.Fill, "80", WebActionStatus.InvalidRequest, "takes a number", "from 0 to 50")
    ];

    // Each waits for its control to become ready, as one that is still loading would.
    private static readonly IReadOnlyList<Misfit> _waitedOn =
    [
        new("Size", WebActionType.Select, "Enormous", WebActionStatus.InvalidRequest, "has no such option", "\"Small one\", \"Large\""),
        new("Size", WebActionType.Select, "Medium", WebActionStatus.NotActionable, "is disabled", "\"Small one\", \"Large\""),
        new("Day", WebActionType.Fill, "Tuesday", WebActionStatus.NotActionable, "read-only", "Click it")
    ];

    [Trait("Category", "External")]
    [SkippableFact]
    public async Task AGestureItsControlDoesNotTake_IsRefusedAsThat_WithWhatToDoInstead()
    {
        await HermeticPage.WithMarkupAsync(fixture, Form, async (sessionId, snapshot) =>
        {
            foreach (var refused in _refused)
            {
                await ShouldRefuseAsync(sessionId, snapshot, refused);
            }

            // What fits is done as before.
            var picked = await ActAsync(sessionId, snapshot, "Size", WebActionType.Select, "Small one");
            picked.Status.ShouldBe(WebActionStatus.Success, picked.ErrorMessage);
            var arrived = await ActAsync(sessionId, snapshot, "Arrival", WebActionType.Fill, "2026-12-27");
            arrived.Status.ShouldBe(WebActionStatus.Success, arrived.ErrorMessage);
            var counted = await ActAsync(sessionId, snapshot, "Quantity", WebActionType.Type, "2.5");
            counted.Status.ShouldBe(WebActionStatus.Success, counted.ErrorMessage);
        });
    }

    [Trait("Category", "External")]
    [SkippableFact]
    public Task WhatIsNotThereToPick_OrNotToBeWritten_IsSaidOnceWaitedFor() => SideBySide.RunAsync(
        _waitedOn,
        waitedOn => HermeticPage.WithOwnPageAsync(
            fixture.Impatient, Form, (sessionId, snapshot) => ShouldRefuseAsync(sessionId, snapshot, waitedOn, fixture.Impatient)));

    // Each done as it was asked, by who writes a value as its own kind of control wants it. Several pages at once,
    // and each case on its form as it came: a field that already holds the answer proves nothing.
    [Trait("Category", "External")]
    [SkippableFact]
    public Task AFieldIsKnownByWhatItIs_AndHoldsWhatItWasGiven() => SideBySide.RunAsync(
        _held.Chunk(7),
        fields => HermeticPage.WithOwnPageAsync(fixture, Form, async (sessionId, _) =>
        {
            foreach (var (control, action, value, held) in fields)
            {
                await HermeticPage.InjectAsync(fixture.Browser, sessionId, Form);
                var snapshot = await fixture.Browser.SnapshotAsync(new SnapshotRequest(sessionId));
                var answer = await ActAsync(sessionId, snapshot.Snapshot, control, action, value);
                answer.Status.ShouldBe(WebActionStatus.Success, $"{control}, {action} \"{value}\": {answer.ErrorMessage}");
                (await HeldAsync(sessionId, control)).ShouldBe(held, $"{control}, {action} \"{value}\"");
            }
        }),
        fields => string.Join(", ", fields.Select(field => field.Control).Distinct()));

    private static readonly IReadOnlyList<(string Control, WebActionType Action, string Value, string Held)> _held =
    [
        ("Guests", WebActionType.Fill, "2 adults", "2 adults"),
        ("Guests", WebActionType.Type, "2 adults", "2 adults"),
        ("Note", WebActionType.Fill, "By the door", "By the door"),
        ("Quantity", WebActionType.Type, "12.5", "12.5"),
        ("Precio", WebActionType.Type, "-1234.5", "-1234.5"),
        ("Precio", WebActionType.Type, "12,5", "12.5"),
        ("Arrival", WebActionType.Type, "2026-01-31", "2026-01-31"),
        ("Arrival", WebActionType.Type, "01/31/2026", "2026-01-31"),
        ("Arrival", WebActionType.Type, "01312026", "2026-01-31"),
        ("Arrival", WebActionType.Type, "", ""),
        ("Hour", WebActionType.Type, "02:30 PM", "14:30"),
        ("Hour", WebActionType.Type, "12:30am", "00:30"),
        ("Hour", WebActionType.Type, "0230PM", "14:30"),
        ("Hour", WebActionType.Type, "9:05", "09:05"),
        ("Moment", WebActionType.Type, "2026-01-31T14:30", "2026-01-31T14:30"),
        ("Moment", WebActionType.Type, "2026-01-31 14:30", "2026-01-31T14:30"),
        ("Moment", WebActionType.Type, "01/31/2026, 02:30 PM", "2026-01-31T14:30"),
        ("Moment", WebActionType.Type, "013120260230PM", "2026-01-31T14:30"),
        ("Paint", WebActionType.Type, "#FF8800", "#ff8800"),
        ("Budget", WebActionType.Type, "30", "30")
    ];

    // Typed key by key, a date goes in by the order its field shows it in, and what comes of another order is a date too.
    [Trait("Category", "External")]
    [SkippableFact]
    public async Task WhatAFieldReadsOtherwiseThanItWasTyped_IsNeverToldAsDone()
    {
        const string form = Form + """<input type="number" aria-label="Rooms" oninput="if (this.value > 9) this.value = 9">""";
        await HermeticPage.WithMarkupAsync(fixture, form, async (sessionId, snapshot) =>
        {
            foreach (var (control, value, held) in new[]
                     {
                         ("Arrival", "31/01/2026", "1202-03-10"), ("Arrival", "2026/01/31", "6013-02-02"),
                         ("Arrival", "13/01/2026", "2026-12-01"), ("Arrival", "20201010", "0101-02-02"),
                         ("Rooms", "12", "9")
                     })
            {
                await ShouldRefuseAsync(sessionId, snapshot, new Misfit(
                    control, WebActionType.Type, value, WebActionStatus.InvalidRequest, $"holds {held} now", ""));
            }

            // Nor is any of what it could not read left in it, or where it was left typed on from.
            foreach (var (control, value, wanted) in new[]
                     {
                         ("Arrival", "31 January 2026", "takes a date"), ("Arrival", "02/31/2026", "takes a date"),
                         ("Hour", "half past two", "takes a time"), ("Quantity", "12,5", "takes a number")
                     })
            {
                await ShouldRefuseAsync(sessionId, snapshot, new Misfit(
                    control, WebActionType.Type, value, WebActionStatus.InvalidRequest, wanted, ""));
                (await fixture.Browser.EvaluateOnSessionAsync<bool>(sessionId,
                    $$"""() => document.querySelector('[aria-label="{{control}}"]').validity.badInput""")).ShouldBeFalse(value);
            }

            (await ActAsync(sessionId, snapshot, "Arrival", WebActionType.Type, "01/31/2026")).Status.ShouldBe(WebActionStatus.Success);
            (await HeldAsync(sessionId, "Arrival")).ShouldBe("2026-01-31");
        });
    }

    private async Task ShouldRefuseAsync(string sessionId, string? snapshot, Misfit refused, PlaywrightWebBrowser? by = null)
    {
        var answer = await ActAsync(sessionId, snapshot, refused.Control, refused.Action, refused.Value, by);

        answer.Status.ShouldBe(refused.Status, $"{refused}: {answer.ErrorMessage}");
        answer.ErrorMessage.ShouldNotBeNull().ShouldContain(refused.Said, Case.Sensitive, refused.ToString());
        answer.Hint.ShouldNotBeNull(refused.ToString()).ShouldContain(refused.Hinted, Case.Sensitive, refused.ToString());
    }

    private Task<string> HeldAsync(string sessionId, string control) => fixture.Browser.EvaluateOnSessionAsync<string>(sessionId,
        $$"""() => { const el = document.querySelector('[aria-label="{{control}}"]'); return el.value ?? el.textContent; }""");

    private Task<WebActionResult> ActAsync(
        string sessionId, string? snapshot, string control, WebActionType action, string? value, PlaywrightWebBrowser? by = null) =>
        (by ?? fixture.Browser).ActionAsync(new WebActionRequest(sessionId, RefOf(snapshot, control), action, value));
}