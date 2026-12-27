using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using McpServerSugary.App;
using McpServerSugary.Store;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// Her insulin pens as the app records them: one open pen of each kind, which insulin, the day she
// first used it and how many days it lasts. A new pen of a kind replaces the open one, which is kept
// as history with the day it was replaced. Every refusal says why and stores nothing.
public class SugaryPenApiTests
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    private static JsonObject Pen(string kind = "rapid", string? insulin = "Fiasp", string? openedOn = "2026-10-01",
        int? days = 28) => new()
        {
            ["kind"] = kind,
            ["insulin"] = insulin,
            ["openedOn"] = openedOn,
            ["days"] = days
        };

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonNode>(_json))!;

    private static async Task<JsonArray> ListAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonNode>("/api/pens"))!.AsArray();

    private static string Text(JsonNode? node, string field) => node![field]!.GetValue<string>();

    [Fact]
    public async Task APen_IsStoredAndListedBackWithItsReplacementDay()
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();

        var created = await client.PostAsJsonAsync("/api/pens", Pen());

        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var listed = (await ListAsync(client)).Single()!;
        Text(listed, "id").ShouldBe(Text(await ReadAsync(created), "id"));
        Text(listed, "kind").ShouldBe("rapid");
        Text(listed, "insulin").ShouldBe("Fiasp");
        Text(listed, "openedOn").ShouldBe("2026-10-01");
        listed["days"]!.GetValue<int>().ShouldBe(28);
        Text(listed, "replaceOn").ShouldBe("2026-10-29");
        listed["replacedOn"].ShouldBeNull();
    }

    // The open pen of the kind is closed on the day the new one was opened; the other kind's stays.
    [Fact]
    public async Task ANewPen_ReplacesTheOpenOneOfItsKind()
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();
        await client.PostAsJsonAsync("/api/pens", Pen("basal", "Tresiba", "2026-09-20", 56));
        await client.PostAsJsonAsync("/api/pens", Pen());

        var replaced = await client.PostAsJsonAsync("/api/pens", Pen(openedOn: "2026-10-20"));

        replaced.StatusCode.ShouldBe(HttpStatusCode.Created);
        var pens = await ListAsync(client);
        pens.Select(p => (Text(p, "kind"), Text(p, "openedOn"), p!["replacedOn"]?.GetValue<string>()))
            .ShouldBe([("rapid", "2026-10-20", null), ("rapid", "2026-10-01", "2026-10-20"), ("basal", "2026-09-20", null)]);
    }

    // Another pen the same day would keep one used for no days at all.
    [Fact]
    public async Task ANewPen_OpenedTheSameDayAsTheOpenOne_IsRefused()
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();
        await client.PostAsJsonAsync("/api/pens", Pen());

        var again = await client.PostAsJsonAsync("/api/pens", Pen(insulin: "Lyumjev"));

        again.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        Text(await ReadAsync(again), "detail").ShouldBe(PenEndpoints.OpenedBeforeCurrent);
        (await ListAsync(client)).Single()!["replacedOn"].ShouldBeNull();
    }

    // The very pen that is open, sent again by her other phone or by one whose first answer was lost, is started
    // already: the refusal told her that her new pen had not been kept.
    [Fact]
    public async Task TheSamePenStartedTwice_IsTheOneAlreadyStarted()
    {
        await using var server = await SugaryServer.StartAsync();
        var phone = await server.SignedInAsync();
        var other = await server.SignedInAsync();
        await phone.PostAsJsonAsync("/api/pens", Pen());
        var started = await ReadAsync(await phone.PostAsJsonAsync("/api/pens", Pen(openedOn: "2026-10-20")));

        var again = await other.PostAsJsonAsync("/api/pens", Pen(insulin: " Fiasp ", openedOn: "2026-10-20"));

        again.StatusCode.ShouldBe(HttpStatusCode.OK);
        Text(await ReadAsync(again), "id").ShouldBe(Text(started, "id"));
        (await ListAsync(phone)).Count.ShouldBe(2);
    }

    // Each of PenRules' refusals is PenRulesTests'; here, that a refused pen is answered with it.
    [Fact]
    public async Task AnIncompletePen_IsRefusedWithWhy()
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();

        var refused = await client.PostAsJsonAsync("/api/pens", Pen(insulin: null));

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        Text(await ReadAsync(refused), "detail").ShouldBe(PenRules.NoInsulin);
        (await ListAsync(client)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnUnknownKind_IsRefusedWithWhy()
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();

        var refused = await client.PostAsJsonAsync("/api/pens", Pen(kind: "inhaled"));

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        Text(await ReadAsync(refused), "detail").ShouldBe(PenEndpoints.UnknownKind);
    }

    // A correction keeps its kind: the insulin, the day and the days are hers to change.
    [Fact]
    public async Task APen_IsCorrected()
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();
        var id = Text(await ReadAsync(await client.PostAsJsonAsync("/api/pens", Pen())), "id");

        var corrected = await client.PutAsJsonAsync($"/api/pens/{id}", Pen("basal", "Lyumjev", "2026-10-03", 30));

        corrected.StatusCode.ShouldBe(HttpStatusCode.OK);
        var pen = (await ListAsync(client)).Single();
        (Text(pen, "kind"), Text(pen, "insulin"), Text(pen, "openedOn"), Text(pen, "replaceOn"))
            .ShouldBe(("rapid", "Lyumjev", "2026-10-03", "2026-11-02"));
    }

    // A replaced pen was in use from the day it was opened to the day it was replaced.
    [Fact]
    public async Task AReplacedPen_IsNotMovedPastItsReplacement()
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();
        var old = Text(await ReadAsync(await client.PostAsJsonAsync("/api/pens", Pen())), "id");
        await client.PostAsJsonAsync("/api/pens", Pen(openedOn: "2026-10-20"));

        var refused = await client.PutAsJsonAsync($"/api/pens/{old}", Pen(openedOn: "2026-10-21"));

        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        Text(await ReadAsync(refused), "detail").ShouldBe(PenEndpoints.OpenedAfterReplaced);
    }

    [Fact]
    public async Task APen_IsDeleted()
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();
        var id = Text(await ReadAsync(await client.PostAsJsonAsync("/api/pens", Pen())), "id");

        (await client.DeleteAsync($"/api/pens/{id}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await ListAsync(client)).ShouldBeEmpty();
        (await client.DeleteAsync($"/api/pens/{id}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // Started by mistake: without it the pen before is the one in use again, or she would have none open and no
    // reminder. The other kind's pens are untouched, and one deleted from the middle passes its days to the one before.
    [Fact]
    public async Task ADeletedPen_GivesItsPlaceBackToTheOneItReplaced()
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();
        await client.PostAsJsonAsync("/api/pens", Pen("basal", "Tresiba", "2026-08-01"));
        await client.PostAsJsonAsync("/api/pens", Pen("basal", "Tresiba", "2026-09-20"));
        await client.PostAsJsonAsync("/api/pens", Pen(openedOn: "2026-09-10"));
        var middle = Text(await ReadAsync(await client.PostAsJsonAsync("/api/pens", Pen(openedOn: "2026-10-01"))), "id");
        var mistaken = Text(await ReadAsync(await client.PostAsJsonAsync("/api/pens", Pen(openedOn: "2026-10-20"))), "id");
        async Task<IEnumerable<(string, string?)>> rapid() => (await ListAsync(client)).Where(p => Text(p, "kind") == "rapid")
            .Select(p => (Text(p, "openedOn"), p!["replacedOn"]?.GetValue<string>()));

        await client.DeleteAsync($"/api/pens/{mistaken}");
        (await rapid()).ShouldBe([("2026-10-01", null), ("2026-09-10", "2026-10-01")]);

        await client.PostAsJsonAsync("/api/pens", Pen(openedOn: "2026-10-22"));
        await client.DeleteAsync($"/api/pens/{middle}");
        (await rapid()).ShouldBe([("2026-10-22", null), ("2026-09-10", "2026-10-22")]);
        (await ListAsync(client)).Count(p => Text(p, "kind") == "basal" && p!["replacedOn"] is null).ShouldBe(1);
    }

    // One person, two phones: one corrects how many days a pen lasts while the other, open on it since
    // before, corrects its insulin. Each change stands; the same field changed on both is refused.
    [Fact]
    public async Task TwoPhonesChangingOnePen_EachChangeStands_AndTheSameFieldIsRefused()
    {
        await using var server = await SugaryServer.StartAsync();
        var phone = await server.SignedInAsync();
        var other = await server.SignedInAsync();
        var saved = await ReadAsync(await phone.PostAsJsonAsync("/api/pens", Pen()));
        var url = $"/api/pens/{Text(saved, "id")}";
        var opened = StaleSheet.Opened(saved, "kind", "insulin", "openedOn", "days");

        (await phone.PutAsJsonAsync(url, StaleSheet.Changed(opened, "days", 30))).StatusCode.ShouldBe(HttpStatusCode.OK);
        var merged = await ReadAsync(await other.PutAsJsonAsync(url, StaleSheet.Changed(opened, "insulin", "Lyumjev")));

        merged["days"]!.GetValue<int>().ShouldBe(30);
        Text(merged, "insulin").ShouldBe("Lyumjev");
        await (await other.PutAsJsonAsync(url, StaleSheet.Changed(opened, "days", 21))).ShouldBeRefusedWithAsync(merged);
        (await ListAsync(phone)).Single()!["days"]!.GetValue<int>().ShouldBe(30);
    }
}