using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// Her own foods, managed from the app: the standalone app's food tests carried over as behaviour at
// the Sugary server's HTTP boundary.
public class SugaryFoodApiTests
{
    private static JsonObject Bread() => new()
    {
        ["name"] = " Pan de molde ",
        ["carbsPer100g"] = 46,
        ["unit"] = "g",
        ["portionGrams"] = 32,
        ["portionCarbs"] = null,
        ["barcode"] = "8480000823298",
        ["source"] = "label"
    };

    private static JsonObject Toast() => new()
    {
        ["name"] = "Tostada del desayuno",
        ["carbsPer100g"] = null,
        ["unit"] = "g",
        ["portionGrams"] = null,
        ["portionCarbs"] = 28,
        ["barcode"] = null,
        ["source"] = "manual"
    };

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonNode>())!;

    private static JsonObject MealWith(string foodId, string eatenAt) => new()
    {
        ["eatenAt"] = eatenAt,
        ["outcome"] = "unknown",
        ["items"] = new JsonArray(new JsonObject
        {
            ["name"] = "Pan de molde",
            ["grams"] = 64,
            ["carbsPer100g"] = 46,
            ["carbsLow"] = 29.4,
            ["carbs"] = 29.4,
            ["carbsHigh"] = 29.4,
            ["source"] = "label",
            ["foodId"] = foodId
        })
    };

    [Fact]
    public async Task AFood_CanBeSavedChangedAndRemoved()
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();

        var created = await client.PostAsJsonAsync("/api/foods", Bread());
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var food = await ReadAsync(created);
        food["name"]!.GetValue<string>().ShouldBe("Pan de molde");
        food["portionGrams"]!.GetValue<double>().ShouldBe(32);
        food["uses"]!.GetValue<int>().ShouldBe(0);
        var id = food["id"]!.GetValue<string>();

        var changed = Bread();
        changed["portionGrams"] = 64;
        (await ReadAsync(await client.PutAsJsonAsync($"/api/foods/{id}", changed)))["portionGrams"]!
            .GetValue<double>().ShouldBe(64);
        (await ReadAsync(await client.GetAsync("/api/foods"))).AsArray().Count.ShouldBe(1);

        (await client.DeleteAsync($"/api/foods/{id}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await ReadAsync(await client.GetAsync("/api/foods"))).AsArray().ShouldBeEmpty();
        (await client.PutAsJsonAsync($"/api/foods/{id}", changed)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AFood_MayHaveOnlyTheCarbsOfItsUsualPortion()
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();

        var food = await ReadAsync(await client.PostAsJsonAsync("/api/foods", Toast()));

        food["carbsPer100g"].ShouldBeNull();
        food["portionCarbs"]!.GetValue<double>().ShouldBe(28);
    }

    [Theory]
    [InlineData("name", " ", "bad-name")]
    [InlineData("carbsPer100g", 140, "density-out-of-range")]
    [InlineData("portionGrams", 0, "portion-out-of-range")]
    [InlineData("portionCarbs", 2001, "portion-carbs-out-of-range")]
    [InlineData("unit", "oz", "unknown-word")]
    [InlineData("barcode", "12ab", "bad-barcode")]
    [InlineData("source", 99, "unknown-word")]
    public async Task AFoodThatMakesNoSense_IsRefused(string field, object value, string code)
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();
        var food = Bread();
        food[field] = JsonValue.Create(value);

        await (await client.PostAsJsonAsync("/api/foods", food)).ShouldBeRefusedAsync(code);
    }

    [Fact]
    public async Task AFood_NeedsEitherADensityOrThePortionsCarbs()
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();
        var food = Toast();
        food["portionCarbs"] = null;

        await (await client.PostAsJsonAsync("/api/foods", food)).ShouldBeRefusedAsync("food-without-carbs");
    }

    [Fact]
    public async Task ASourceItCannotRead_IsRejected()
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();
        var food = Bread();
        food["source"] = "guess";

        (await client.PostAsJsonAsync("/api/foods", food)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Foods_AreListedWithTheOnesEatenMostRecentlyFirst()
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();
        var bread = (await ReadAsync(await client.PostAsJsonAsync("/api/foods", Bread())))["id"]!.GetValue<string>();
        await client.PostAsJsonAsync("/api/foods", Toast());
        await client.PostAsJsonAsync("/api/meals", MealWith(bread, "2026-10-10T08:00:00+02:00"));
        await client.PostAsJsonAsync("/api/meals", MealWith(bread, "2026-10-11T08:00:00+02:00"));

        var foods = (await ReadAsync(await client.GetAsync("/api/foods"))).AsArray();

        foods.Select(f => f!["name"]!.GetValue<string>()).ShouldBe(["Pan de molde", "Tostada del desayuno"]);
        foods[0]!["uses"]!.GetValue<int>().ShouldBe(2);
        foods[0]!["lastUsedAt"]!.GetValue<DateTimeOffset>()
            .ShouldBe(DateTimeOffset.Parse("2026-10-11T06:00:00Z", CultureInfo.InvariantCulture));
        foods[1]!["lastUsedAt"].ShouldBeNull();
    }

    [Fact]
    public async Task AMealItem_RemembersTheFoodItCameFrom()
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();
        var id = (await ReadAsync(await client.PostAsJsonAsync("/api/foods", Bread())))["id"]!.GetValue<string>();

        await client.PostAsJsonAsync("/api/meals", MealWith(id, "2026-10-11T08:00:00+02:00"));

        (await ReadAsync(await client.GetAsync("/api/meals")))[0]!["items"]![0]!["foodId"]!.GetValue<string>()
            .ShouldBe(id);
    }

    [Fact]
    public async Task AFoodSavedInTheApp_IsInTheMountOnTheNextRead()
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();

        var id = (await ReadAsync(await client.PostAsJsonAsync("/api/foods", Bread())))["id"]!.GetValue<string>();

        (await server.QueryAsync($"select name, carbs_per_100, unit, portion_amount, barcode, source from foods where food_id = '{id}'"))
            .Single()!.AsArray().Select(cell => cell!.ToString()).ShouldBe(["Pan de molde", "46", "g", "32", "8480000823298", "label"]);
    }

    // A food is the household's: one person corrects its carbs while another, on a sheet opened before,
    // sets its usual portion. Each change stands; the same field changed by both is refused.
    [Fact]
    public async Task TwoPeopleChangingOneFood_EachChangeStands_AndTheSameFieldIsRefused()
    {
        await using var server = await SugaryServer.StartAsync();
        var ana = server.As(SugaryServer.Her);
        var dani = server.As(SugaryServer.Him);
        var opened = Bread();
        var id = (await ReadAsync(await ana.PostAsJsonAsync("/api/foods", opened)))["id"]!.GetValue<string>();
        opened["name"] = "Pan de molde";

        var anas = (JsonObject)opened.DeepClone();
        anas["carbsPer100g"] = 44;
        anas["loaded"] = opened.DeepClone();
        (await ana.PutAsJsonAsync($"/api/foods/{id}", anas)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var danis = (JsonObject)opened.DeepClone();
        danis["portionGrams"] = 40;
        danis["loaded"] = opened.DeepClone();
        var merged = await ReadAsync(await dani.PutAsJsonAsync($"/api/foods/{id}", danis));
        merged["carbsPer100g"]!.GetValue<double>().ShouldBe(44);
        merged["portionGrams"]!.GetValue<double>().ShouldBe(40);

        var clash = (JsonObject)opened.DeepClone();
        clash["carbsPer100g"] = 50;
        clash["loaded"] = opened.DeepClone();
        await (await dani.PutAsJsonAsync($"/api/foods/{id}", clash)).ShouldBeRefusedWithAsync(merged);
        var kept = (await ReadAsync(await ana.GetAsync("/api/foods"))).AsArray().ShouldHaveSingleItem()!;
        kept["carbsPer100g"]!.GetValue<double>().ShouldBe(44);
    }
}