using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using McpServerSugary.Store;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.McpServerTests;

// Her blood readings as the app records them: a finger-prick's value in mg/dL and when she took it,
// kept apart from her sensor's readings. Every refusal says why and stores nothing.
public class SugaryBloodReadingApiTests
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    private static JsonObject Reading(
        double? mgPerDl = 52, string? measuredAt = "2026-10-11T10:00:00+02:00", string? note = null) => new()
        {
            ["mgPerDl"] = mgPerDl,
            ["measuredAt"] = measuredAt,
            ["note"] = note
        };

    // An hour ahead rather than a minute: a long run must not catch up with it inside the server's
    // few minutes of slack.
    private static string Ago(TimeSpan span) =>
        DateTimeOffset.UtcNow.Subtract(span).ToString("O", CultureInfo.InvariantCulture);

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonNode>(_json))!;

    private static async Task<JsonArray> ListAsync(HttpClient client, string query = "") =>
        (await client.GetFromJsonAsync<JsonNode>($"/api/blood-readings{query}"))!.AsArray();

    private static async Task<string> CreatedIdAsync(HttpClient client, JsonObject reading)
    {
        var response = await client.PostAsJsonAsync("/api/blood-readings", reading);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await ReadAsync(response))["id"]!.GetValue<string>();
    }

    [Fact]
    public async Task AReading_IsStoredAndListedBack()
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();

        var id = await CreatedIdAsync(client, Reading(50.4, note: " sensor said 71 "));

        var listed = (await ListAsync(client)).Single()!;
        listed["id"]!.GetValue<string>().ShouldBe(id);
        listed["mgPerDl"]!.GetValue<double>().ShouldBe(50.4);
        listed["note"]!.GetValue<string>().ShouldBe("sensor said 71");
        DateTimeOffset.Parse(listed["measuredAt"]!.GetValue<string>(), CultureInfo.InvariantCulture)
            .ShouldBe(DateTimeOffset.Parse("2026-10-11T08:00:00Z", CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Readings_AreListedNewestFirst_PagedAndForAPeriod()
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();
        await CreatedIdAsync(client, Reading(60, "2026-10-10T09:00:00Z"));
        await CreatedIdAsync(client, Reading(62, "2026-10-12T09:00:00Z"));
        await CreatedIdAsync(client, Reading(61, "2026-10-11T09:00:00Z"));

        (await ListAsync(client)).Select(r => r!["mgPerDl"]!.GetValue<double>()).ShouldBe([62, 61, 60]);
        (await ListAsync(client, "?skip=1&take=1")).Select(r => r!["mgPerDl"]!.GetValue<double>()).ShouldBe([61]);
        (await ListAsync(client, "?from=2026-10-11T00:00:00Z&to=2026-10-12T09:00:00Z"))
            .Select(r => r!["mgPerDl"]!.GetValue<double>()).ShouldBe([61]);
    }

    // A meter reads from 20 to 600 mg/dL; past either it shows LO or HI, which is no number to keep.
    [Theory]
    [InlineData(20)]
    [InlineData(600)]
    public async Task AMetersWholeRange_IsKept(double mgPerDl)
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();

        (await client.PostAsJsonAsync("/api/blood-readings", Reading(mgPerDl))).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    public static TheoryData<string, JsonObject, string> Refusals => new()
    {
        { "no time", Reading(measuredAt: null), "A blood reading needs the time it was taken." },
        { "no value", Reading(mgPerDl: null), "A blood reading is between 20 and 600 mg/dL." },
        { "under a meter's range", Reading(19.9), "A blood reading is between 20 and 600 mg/dL." },
        { "over a meter's range", Reading(600.1), "A blood reading is between 20 and 600 mg/dL." },
        { "a note too long", Reading(note: new string('a', 201)), "A note can be at most 200 characters." },
        { "in the future", Reading(measuredAt: Ago(TimeSpan.FromHours(-1))), "A blood reading can't be in the future." }
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task ARefusedReading_SaysWhyAndStoresNothing(string _, JsonObject reading, string sentence)
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();

        var response = await client.PostAsJsonAsync("/api/blood-readings", reading);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ReadAsync(response))["detail"]!.GetValue<string>().ShouldBe(sentence);
        (await ListAsync(client)).ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task ARefusedReplace_SaysWhyAndLeavesTheReadingAsItWas(string _, JsonObject reading, string sentence)
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();
        var id = await CreatedIdAsync(client, Reading());

        var response = await client.PutAsJsonAsync($"/api/blood-readings/{id}", reading);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await ReadAsync(response))["detail"]!.GetValue<string>().ShouldBe(sentence);
        (await ListAsync(client)).Single()!["mgPerDl"]!.GetValue<double>().ShouldBe(52);
    }

    [Fact]
    public async Task AReading_CanBeChangedAndDeleted()
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();
        var id = await CreatedIdAsync(client, Reading());

        (await client.PutAsJsonAsync($"/api/blood-readings/{id}", Reading(48))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ListAsync(client)).Single()!["mgPerDl"]!.GetValue<double>().ShouldBe(48);

        (await client.DeleteAsync($"/api/blood-readings/{id}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await ListAsync(client)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnUnknownReading_IsNotFound()
    {
        await using var server = await SugaryServer.StartAsync();
        var client = await server.SignedInAsync();

        (await client.PutAsJsonAsync($"/api/blood-readings/{Guid.NewGuid()}", Reading())).StatusCode
            .ShouldBe(HttpStatusCode.NotFound);
        (await client.DeleteAsync($"/api/blood-readings/{Guid.NewGuid()}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task EachPerson_KeepsTheirOwnReadings()
    {
        await using var server = await SugaryServer.StartAsync();
        var her = server.As(SugaryServer.Her);
        var him = server.As(SugaryServer.Him);

        var id = await CreatedIdAsync(her, Reading());

        (await him.GetFromJsonAsync<JsonArray>("/api/blood-readings"))!.ShouldBeEmpty();
        (await him.PutAsJsonAsync($"/api/blood-readings/{id}", Reading(48))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await him.DeleteAsync($"/api/blood-readings/{id}")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await ListAsync(her)).Single()!["mgPerDl"]!.GetValue<double>().ShouldBe(52);
    }

    // A holder of everyone's log reads hers by naming her, and writes none of it.
    [Fact]
    public async Task AReader_ReadsHerReadings_AndWritesNone()
    {
        var reader = new Account("household-home", "user-reader");
        await using var server = await SugaryServer.StartAsync(sugaryPeople: new HouseholdSugaryPeople([
            new SugaryPerson(SugaryServer.Her.UserId, "Her", ReadsEveryLog: false, UsesSugary: true),
            new SugaryPerson(reader.UserId, "Reader", ReadsEveryLog: true, UsesSugary: true)
        ]));
        var id = await CreatedIdAsync(server.As(SugaryServer.Her), Reading());
        var asHer = $"?person={SugaryServer.Her.UserId}";
        var viewer = server.As(reader);

        (await ListAsync(viewer, asHer)).Single()!["id"]!.GetValue<string>().ShouldBe(id);
        (await viewer.PostAsJsonAsync($"/api/blood-readings{asHer}", Reading())).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await viewer.PutAsJsonAsync($"/api/blood-readings/{id}{asHer}", Reading(48))).StatusCode
            .ShouldBe(HttpStatusCode.Forbidden);
        (await viewer.DeleteAsync($"/api/blood-readings/{id}{asHer}")).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await ListAsync(server.As(SugaryServer.Her))).Single()!["mgPerDl"]!.GetValue<double>().ShouldBe(52);
    }

    // One person, two phones: each change stands; the same field changed on both is refused.
    [Fact]
    public async Task TwoPhonesChangingOneReading_EachChangeStands_AndTheSameFieldIsRefused()
    {
        await using var server = await SugaryServer.StartAsync();
        var phone = await server.SignedInAsync();
        var other = await server.SignedInAsync();
        var saved = await ReadAsync(await phone.PostAsJsonAsync("/api/blood-readings", Reading()));
        var url = $"/api/blood-readings/{saved["id"]!.GetValue<string>()}";
        var opened = StaleSheet.Opened(saved, "mgPerDl", "measuredAt", "note");

        (await phone.PutAsJsonAsync(url, StaleSheet.Changed(opened, "note", "after the walk"))).StatusCode
            .ShouldBe(HttpStatusCode.OK);
        var merged = await ReadAsync(await other.PutAsJsonAsync(url, StaleSheet.Changed(opened, "mgPerDl", 49)));

        merged["note"]!.GetValue<string>().ShouldBe("after the walk");
        merged["mgPerDl"]!.GetValue<double>().ShouldBe(49);
        (await other.PutAsJsonAsync(url, StaleSheet.Changed(opened, "note", "before lunch"))).StatusCode
            .ShouldBe(HttpStatusCode.Conflict);
        (await ListAsync(phone)).Single()!["note"]!.GetValue<string>().ShouldBe("after the walk");
    }

    // An existing log upgrades in place: the server opens a database made before blood readings existed,
    // gains the table and loses nothing.
    [Fact]
    public async Task ALogFromBeforeBloodReadings_GainsThemOnStart_AndKeepsItsMeals()
    {
        var directory = Path.Combine(Path.GetTempPath(), "sugary-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "sugary.db");
        await using (var db = new SugaryDbContext(
                         new DbContextOptionsBuilder<SugaryDbContext>().UseSqlite($"Data Source={path}").Options))
        {
            await db.GetService<IMigrator>().MigrateAsync("20261123200131_WidgetTokens");
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO Meals (Id, EatenAt, Outcome, CarbsLow, Carbs, CarbsHigh, UserId, TenantId) "
                + "VALUES ({0}, '2026-10-01 12:00:00', 'Unknown', 40, 50, 60, {1}, {2})",
                Guid.NewGuid().ToString().ToUpperInvariant(), SugaryServer.Her.UserId, SugaryServer.Her.TenantId);
        }

        SqliteConnection.ClearAllPools();

        try
        {
            await using var server = await SugaryServer.StartAsync(configure: settings => settings with
            {
                DatabasePath = path
            });
            var client = await server.SignedInAsync();

            (await client.GetFromJsonAsync<JsonNode>("/api/meals"))!.AsArray().Count.ShouldBe(1);
            await CreatedIdAsync(client, Reading());
            (await ListAsync(client)).Count.ShouldBe(1);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }
}