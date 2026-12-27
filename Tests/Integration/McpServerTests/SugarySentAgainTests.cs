using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// A new record is named by the app (`?id=`). One whose answer never reached the phone may have been kept: she is
// told there was no connection, and what she then sends, changed or not, is that record and never a second one.
public class SugarySentAgainTests
{
    public static TheoryData<string, string, string, string> Records => new()
    {
        { "doses", """{"takenAt":"2026-11-05T09:00:00Z","units":4,"kind":"rapid"}""", "units", "5" },
        { "exercise", """{"kind":"walk","startedAt":"2026-11-05T09:00:00Z","endedAt":"2026-11-05T09:30:00Z"}""", "note", "\"with Ana\"" },
        { "blood-readings", """{"mgPerDl":111,"measuredAt":"2026-11-05T09:00:00Z"}""", "mgPerDl", "112" },
        { "pens", """{"kind":"rapid","insulin":"Test","openedOn":"2026-10-20","days":28}""", "days", "30" },
        { "periods", """{"start":"2026-10-20","end":"2026-10-24"}""", "end", "\"2026-10-25\"" },
        { "measurements", """{"kind":"weight","on":"2026-10-20","value":61}""", "value", "62" },
        { "foods", """{"name":"Rice","carbsPer100g":28,"source":"manual"}""", "carbsPer100g", "29" }
    };

    [Theory]
    [MemberData(nameof(Records))]
    public async Task ANewRecordSentAgainAfterItsAnswerWasLost_IsTheOneKept_AsItNowSays(
        string path, string body, string changed, string value)
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();
        var asked = $"/api/{path}?id={Guid.NewGuid()}";
        var record = JsonNode.Parse(body)!.AsObject();
        var first = await ReadAsync(await client.PostAsJsonAsync(asked, record));

        (await ReadAsync(await client.PostAsJsonAsync(asked, record)))["id"]!.ToJsonString()
            .ShouldBe(first["id"]!.ToJsonString());
        record[changed] = JsonNode.Parse(value);
        await ReadAsync(await client.PostAsJsonAsync(asked, record));

        var kept = (await client.GetFromJsonAsync<JsonArray>($"/api/{path}"))!.ShouldHaveSingleItem()!;
        kept["id"]!.ToJsonString().ShouldBe(first["id"]!.ToJsonString());
        kept[changed]!.ToJsonString().ShouldBe(value);
        asked.ShouldEndWith(kept["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task ARecipeSentAgain_IsTheOneKept_AsItNowSays()
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();
        var food = await ReadAsync(await client.PostAsJsonAsync(
            "/api/foods", JsonNode.Parse("""{"name":"Rice","carbsPer100g":28,"source":"manual"}""")));
        JsonObject Recipe(int servings) => new()
        {
            ["name"] = "Rice pudding",
            ["servings"] = servings,
            ["ingredients"] = new JsonArray(new JsonObject { ["foodId"] = food["id"]!.DeepClone(), ["amount"] = 200 })
        };
        var asked = $"/api/recipes?id={Guid.NewGuid()}";
        await ReadAsync(await client.PostAsJsonAsync(asked, Recipe(4)));

        await ReadAsync(await client.PostAsJsonAsync(asked, Recipe(6)));

        (await client.GetFromJsonAsync<JsonArray>("/api/recipes"))!.ShouldHaveSingleItem()!["servings"]!
            .GetValue<double>().ShouldBe(6);
    }

    // The insulin saved with the meal is a dose of its own: two of them on record would be one she did not take.
    [Theory]
    [InlineData(4d, 1)]
    [InlineData(5d, 1)]
    [InlineData(null, 0)]
    public async Task AMealSentAgain_IsTheOneKept_WithTheInsulinItNowSays(double? units, int doses)
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();
        var asked = $"/api/meals?id={Guid.NewGuid()}";
        await ReadAsync(await client.PostAsJsonAsync(asked, Meal("Soup", 4)));

        var answered = await ReadAsync(await client.PostAsJsonAsync(asked, Meal("Lentils", units)));

        var kept = (await client.GetFromJsonAsync<JsonArray>("/api/meals"))!.ShouldHaveSingleItem()!;
        kept.ToJsonString().ShouldBe(answered.ToJsonString());
        kept["items"]!.AsArray().ShouldHaveSingleItem()!["name"]!.GetValue<string>().ShouldBe("Lentils");
        kept["doses"]!.AsArray().Select(dose => dose!["units"]!.GetValue<double?>())
            .ShouldBe(Enumerable.Repeat(units, doses));
        (await client.GetFromJsonAsync<JsonArray>("/api/doses"))!.Select(dose => dose!["units"]!.GetValue<double?>())
            .ShouldBe(Enumerable.Repeat(units, doses));
    }

    private static JsonObject Meal(string food, double? units) => new()
    {
        ["eatenAt"] = "2026-11-05T09:00:00Z",
        ["outcome"] = "unknown",
        ["items"] = new JsonArray(new JsonObject
        {
            ["name"] = food,
            ["carbsLow"] = 20,
            ["carbs"] = 20,
            ["carbsHigh"] = 20,
            ["source"] = "manual"
        }),
        ["dose"] = units is null ? null : new JsonObject { ["units"] = units }
    };

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBeOneOf(HttpStatusCode.OK, HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
    }
}