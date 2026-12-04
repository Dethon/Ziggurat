using System.Net;
using System.Text;
using System.Text.Json;
using Accounts.Commands;
using Accounts.Store;
using Domain.DTOs;
using Domain.DTOs.Household;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using StackExchange.Redis;

namespace Tests.Integration.Accounts;

public partial class HouseholdConfigurationTests
{
    [Fact]
    public async Task ASectionSavedUnderAnOldSchemaVersion_IsReadMigratedForward()
    {
        await using var server = await StartAsync();
        var household = await server.SeedHouseholdAsync("Casa");
        // Version 0: a document from before it named its version, written as the store keeps one.
        await using (var db = await server.Service<IDbContextFactory<AccountsDbContext>>().CreateDbContextAsync())
        {
            db.HouseholdSections.Add(new HouseholdSection
            {
                Id = Tokens.NewId(), TenantId = household, Section = HouseholdSections.Settings,
                Document = """{ "name": "Casa Crespo", "timeZone": "Atlantic/Canary" }"""
            });
            await db.SaveChangesAsync();
        }

        var config = await AgentViewAsync(server, household);
        var (exit, printed) = await server.RunAsync(
            AccountsCommand.GetHouseholdConfig, "--household", household, "--section", HouseholdSections.Settings);

        config.Settings.ShouldBe(new HouseholdSettings { Name = "Casa Crespo", TimeZone = "Atlantic/Canary" });
        exit.ShouldBe(0, printed);
        JsonDocument.Parse(printed).RootElement.GetProperty(SectionSchema.VersionProperty).GetInt32()
            .ShouldBe(HouseholdSections.SettingsSchema.CurrentVersion);
    }

    [Fact]
    public async Task ASectionSetUnderAnOldSchemaVersion_IsStoredAtTheCurrentOne()
    {
        await using var server = await StartAsync();
        var household = await server.SeedHouseholdAsync("Casa");

        var (exit, output) = await SetAsync(server, household, HouseholdSections.Features, """{ "idealista": true }""");

        exit.ShouldBe(0, output);
        var stored = JsonDocument.Parse(await StoredAsync(server, household, HouseholdSections.Features)).RootElement;
        stored.GetProperty(SectionSchema.VersionProperty).GetInt32().ShouldBe(HouseholdSections.FeaturesSchema.CurrentVersion);
        stored.GetProperty("idealista").GetBoolean().ShouldBeTrue();
        stored.GetProperty("memory").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task AHouseholdThatSavedNothing_ReadsAsEachSectionsDefaults()
    {
        await using var server = await StartAsync();
        var household = await server.SeedHouseholdAsync("Casa");

        var config = await AgentViewAsync(server, household);

        config.ShouldSatisfyAllConditions(
            () => config.IsHome.ShouldBeFalse(),
            () => config.Settings.Name.ShouldBe("Casa"),
            () => config.Settings.TimeZone.ShouldBe(TimeZoneInfo.Local.Id),
            () => config.Agents.Agents.ShouldBeEmpty(),
            () => config.Features.ShouldBe(new FeaturesSection()),
            () => config.Spaces.Spaces.ShouldBe([HouseholdSpace.Default]),
            () => config.OpenRouterApiKey.ShouldBeNull());
    }

    [Fact]
    public async Task ASecret_IsNeverInTheStoreInTheClear()
    {
        await using var server = await StartAsync();
        var household = await server.SeedHouseholdAsync("Casa");

        var (exit, output) = await SetAsync(server, household, HouseholdSections.Keys, _keys);

        exit.ShouldBe(0, output);
        output.ShouldNotContain(OpenRouterKey);
        await using (var db = await server.Service<IDbContextFactory<AccountsDbContext>>().CreateDbContextAsync())
        {
            (await db.HouseholdSections.SingleAsync(s => s.Section == HouseholdSections.Keys)).Document.ShouldContain("\"sealed\"");
        }

        // The write-ahead log too, where SQLite keeps what it has not checkpointed yet.
        var files = await server.StoredFilesAsync();
        files.ShouldNotBeEmpty();
        foreach (var (file, bytes) in files)
        {
            foreach (var secret in new[] { OpenRouterKey, IdealistaKey, IdealistaSecret, JackToken })
            {
                bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)).ShouldBe(-1, $"{secret} in {file}");
            }
        }
    }

    // The agent's view of every box keeps each one's models in its household's picker.
    [Fact]
    public async Task AHouseholdsLemonadeBox_IsTheAgentsAlone_InItsViewAndInEveryBoxesView()
    {
        await using var server = await StartAsync();
        var (household, _) = await server.SeedHouseholdAsync("Casa", "Ana");
        var bare = await server.SeedHouseholdAsync("Nueva");
        await SetAsync(server, household, HouseholdSections.Keys, """
            { "lemonade": { "apiUrl": "https://box.example.org/api/v1", "apiKey": "lemonade-box-key" } }
            """);

        var view = await AgentViewAsync(server, household);
        var boxes = await AskAsync<HouseholdLemonadeBoxes>(server, Agent, HouseholdConfigProtocol.LemonadeBoxesView,
            new HouseholdConfigQuery(CallToken: AgentToken()));
        var unsigned = await PostAsync(server, Agent, HouseholdConfigProtocol.LemonadeBoxesView, new HouseholdConfigQuery());
        var telegram = await PostAsync(server, Telegram, HouseholdConfigProtocol.LemonadeBoxesView, new HouseholdConfigQuery());

        view.Lemonade.ShouldBe(new LemonadeBox("https://box.example.org/api/v1", "lemonade-box-key"));
        (await AgentViewAsync(server, bare)).Lemonade.ShouldBeNull();
        boxes.Boxes.ShouldBe([new HouseholdLemonadeBox(household, new LemonadeBox("https://box.example.org/api/v1", "lemonade-box-key"))]);
        unsigned.StatusCode.ShouldNotBe(HttpStatusCode.OK);
        telegram.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    // The address is dialled by the agent, so the rules hold it to one: absolute, http or https.
    [Theory]
    [InlineData("box.local:8000")]
    [InlineData("ftp://box.example.org/")]
    [InlineData("")]
    public void ALemonadeBoxThatIsNoAddress_IsRefusedByTheSectionsRules(string apiUrl) =>
        HouseholdSections.KeysSchema.Problems(HouseholdSections.KeysSchema.Write(
                new KeysSection { Lemonade = new LemonadeBox(apiUrl, null) }))
            .ShouldContain(problem => problem.Contains("lemonade"));

    // A box behind the household's router is reached through its kit's forwarder.
    [Fact]
    public async Task AKitLemonadeBox_IsCarriedInTheViews_WithNoAddressAndNoKey()
    {
        await using var server = await StartAsync();
        var (household, _) = await server.SeedHouseholdAsync("Casa", "Ana");
        await SetAsync(server, household, HouseholdSections.Keys, """{ "lemonade": { "throughKit": true } }""");

        var view = await AgentViewAsync(server, household);
        var boxes = await AskAsync<HouseholdLemonadeBoxes>(server, Agent, HouseholdConfigProtocol.LemonadeBoxesView,
            new HouseholdConfigQuery(CallToken: AgentToken()));

        view.Lemonade.ShouldBe(LemonadeBox.Kit);
        boxes.Boxes.ShouldBe([new HouseholdLemonadeBox(household, LemonadeBox.Kit)]);
    }

    [Theory]
    [InlineData("https://box.example.org/api/v1", null)]
    [InlineData(null, "a-key")]
    public void AKitLemonadeBoxThatAlsoNamesAnAddressOrKey_IsRefusedByTheSectionsRules(string? apiUrl, string? apiKey) =>
        HouseholdSections.KeysSchema.Problems(HouseholdSections.KeysSchema.Write(
                new KeysSection { Lemonade = new LemonadeBox(apiUrl, apiKey, ThroughKit: true) }))
            .ShouldContain(problem => problem.Contains("lemonade"));

    [Fact]
    public void AnAgentNamingTheLemonadeServerAsAToolServer_IsRefusedByTheSectionsRules() =>
        HouseholdSections.AgentsSchema.Problems(HouseholdSections.AgentsSchema.Write(new AgentsSection
        {
            Agents = [new HouseholdAgent { Id = "jonas", Definition = new AgentDefinition
                {
                    Id = "jonas", Name = "Jonas", Model = "m", McpServerEndpoints = ["vault", "lemonade"]
                } }]
        }))
            .ShouldContain(problem => problem.Contains("lemonade") && problem.Contains("not a tool server"));

    [Fact]
    public void AKitLemonadeBox_PassesTheSectionsRules() =>
        HouseholdSections.KeysSchema.Problems(HouseholdSections.KeysSchema.Write(new KeysSection { Lemonade = LemonadeBox.Kit }))
            .ShouldBeEmpty();
}