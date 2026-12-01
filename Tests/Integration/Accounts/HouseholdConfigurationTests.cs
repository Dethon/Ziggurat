using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Accounts.Commands;
using Accounts.Members;
using Accounts.Signing;
using Accounts.Store;
using Accounts.Tunnels;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.Tunnel;
using Domain.Outposts;
using Domain.Prompts;
using Domain.Security;
using Domain.Security.Sealing;
using Domain.Security.Signing;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using StackExchange.Redis;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Accounts;

// A household's configuration as the accounts service keeps and answers it (seam 1): sections stored
// and carried forward to their current shape, secrets sealed at rest and unsealed only into the view
// of the server they belong to, the household taken from what the asker was handed for it and never
// from what it names, a save announced to every reader, and the master key rotated without
// re-sealing a secret.
public class HouseholdConfigurationTests(RedisFixture redis) : IClassFixture<RedisFixture>
{
    private const string Agent = "agent-credential";
    private const string Idealista = "idealista-credential";
    private const string Scheduling = "scheduling-credential";
    private const string SignalR = "signalr-credential";
    private const string Telegram = "telegram-credential";
    private const string Sugary = "sugary-credential";
    private const string Timers = "timers-credential";
    private const string Apps = "apps-credential";

    private const string OpenRouterKey = "sk-or-v1-household-openrouter-key";
    private const string IdealistaKey = "idealista-api-key-of-the-household";
    private const string IdealistaSecret = "idealista-secret-of-the-household";
    private const string JackToken = "111111:jack-bot-token-of-the-household";

    private static readonly string _keys = $$"""
        {
          "schemaVersion": 1,
          "openRouter": { "apiKey": "{{OpenRouterKey}}" },
          "idealista": { "apiKey": "{{IdealistaKey}}", "secret": "{{IdealistaSecret}}" },
          "telegramBots": { "jack": { "token": "{{JackToken}}" } }
        }
        """;

    private Task<AccountsServer> StartAsync(string? masterKey = null, string? directory = null) =>
        AccountsServer.StartAsync(s => s with
        {
            Callers = new Dictionary<string, string>
            {
                ["agent"] = Agent,
                ["mcp-idealista"] = Idealista,
                ["mcp-scheduling"] = Scheduling,
                ["mcp-channel-signalr"] = SignalR,
                ["mcp-channel-telegram"] = Telegram,
                ["mcp-sugary"] = Sugary,
                ["mcp-timers"] = Timers,
                ["mcp-apps"] = Apps
            },
            Redis = new() { ConnectionString = redis.ConnectionString },
            HouseholdConfig = new() { MasterKey = masterKey ?? AccountsServer.MasterKey }
        }, directory);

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

    // A file kept from before is saved as today's shape, so the store never holds an old one it wrote.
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

    // A household made by somebody who configured nothing yet still has a configuration to read.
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

    [Fact]
    public async Task EachSecret_IsUnsealedOnlyIntoTheViewOfTheServerItBelongsTo()
    {
        await using var server = await StartAsync();
        var (household, person) = await server.SeedHouseholdAsync("Casa", "Ana");
        await SetAsync(server, household, HouseholdSections.Keys, _keys);

        var agent = await RawAsync(server, Agent, HouseholdConfigProtocol.AgentView, new HouseholdConfigQuery(household, AgentToken()));
        var idealista = await RawAsync(server, Idealista, HouseholdConfigProtocol.IdealistaView,
            new HouseholdConfigQuery(CallToken: CallToken("mcp-idealista", household, person)));
        var scheduling = await RawAsync(server, Scheduling, HouseholdConfigProtocol.SettingsView,
            new HouseholdConfigQuery(CallToken: CallToken("mcp-scheduling", household, person)));
        var bots = await RawAsync(server, Telegram, HouseholdConfigProtocol.TelegramBotsView, new { });

        agent.ShouldSatisfyAllConditions(
            () => agent.ShouldContain(OpenRouterKey),
            () => agent.ShouldNotContain(IdealistaKey),
            () => agent.ShouldNotContain(IdealistaSecret),
            () => agent.ShouldNotContain(JackToken));
        JsonSerializer.Deserialize<HouseholdConfigAnswer<IdealistaKeys>>(idealista, JsonSerializerOptions.Web)
            .ShouldBe(new HouseholdConfigAnswer<IdealistaKeys>(household, new IdealistaKeys(IdealistaKey, IdealistaSecret)));
        idealista.ShouldNotContain(OpenRouterKey);
        idealista.ShouldNotContain(JackToken);
        foreach (var secret in new[] { OpenRouterKey, IdealistaKey, IdealistaSecret, JackToken })
        {
            scheduling.ShouldNotContain(secret);
        }

        JsonSerializer.Deserialize<HouseholdTelegramBots>(bots, JsonSerializerOptions.Web)!.Bots
            .ShouldBe([new HouseholdTelegramBot(household, "jack", JackToken)]);
        bots.ShouldNotContain(OpenRouterKey);
        bots.ShouldNotContain(IdealistaKey);
    }

    // A household's own Lemonade box is the agent's to reach: its address and key ride the agent's view
    // of that household, and the agent's own view of every box (to keep each one's models in the
    // household's picker) lists them all; nobody else is told the key.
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

    // A box behind the household's router is reached through its kit's forwarder: the section says so
    // and holds neither an address nor a key, and the views carry exactly that.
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

    // A box is reached one way: at its address, or through the kit with nothing else said.
    [Theory]
    [InlineData("https://box.example.org/api/v1", null)]
    [InlineData(null, "a-key")]
    public void AKitLemonadeBoxThatAlsoNamesAnAddressOrKey_IsRefusedByTheSectionsRules(string? apiUrl, string? apiKey) =>
        HouseholdSections.KeysSchema.Problems(HouseholdSections.KeysSchema.Write(
                new KeysSection { Lemonade = new LemonadeBox(apiUrl, apiKey, ThroughKit: true) }))
            .ShouldContain(problem => problem.Contains("lemonade"));

    // The household's lemonade server is its Lemonade forwarder, which carries chat and serves no tools.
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

    // The timers server shows when a timer fires on the calling household's clock, so it reads that
    // household's settings on the call token it was called with, for its own audience alone.
    [Fact]
    public async Task TheTimersServer_ReadsTheSettingsOfTheHouseholdItsCallTokenNames()
    {
        await using var server = await StartAsync();
        var (household, person) = await server.SeedHouseholdAsync("Casa", "Ana");
        await SetAsync(server, household, HouseholdSections.Settings, """{ "name": "Casa", "timeZone": "America/New_York" }""");

        var answered = await AskAsync<HouseholdConfigAnswer<HouseholdSettings>>(server, Timers, HouseholdConfigProtocol.SettingsView,
            new HouseholdConfigQuery(CallToken: CallToken("mcp-timers", household, person)));
        var anotherServers = await PostAsync(server, Timers, HouseholdConfigProtocol.SettingsView,
            new HouseholdConfigQuery(CallToken: CallToken("mcp-scheduling", household, person)));

        answered.Section.TimeZone.ShouldBe("America/New_York");
        (await RefusalAsync(anotherServers, HttpStatusCode.NotFound)).Reason.ShouldBe(HouseholdConfigRefusal.Unproven);
    }

    // Sugary checks what the person's sugary agent reads before a photo is sent, so it reads the agents
    // of the person's household on the assertion its request carried, as the chat hub does on its own.
    [Fact]
    public async Task Sugary_ReadsTheAgentsOfThePersonsHouseholdOnItsOwnChannel()
    {
        await using var server = await StartAsync();
        var household = await server.SeedHouseholdAsync("Casa");
        await SetAsync(server, household, HouseholdSections.Agents, """
            { "agents": [ { "id": "sugary", "template": "sugary", "name": "Sugary" } ] }
            """);
        var assertions = server.Service<Assertions>();

        var agents = await AskAsync<HouseholdConfigAnswer<HouseholdAgentNames>>(server, Sugary, HouseholdConfigProtocol.AgentNamesView,
            new HouseholdConfigQuery(Assertion: assertions.OfGuest(household, "sugary")));
        var onTheHub = await PostAsync(server, Sugary, HouseholdConfigProtocol.AgentNamesView,
            new HouseholdConfigQuery(Assertion: assertions.OfGuest(household, "signalr")));

        agents.Section.Agents.ShouldHaveSingleItem().Id.ShouldBe("sugary");
        (await RefusalAsync(onTheHub, HttpStatusCode.NotFound)).Reason.ShouldBe(HouseholdConfigRefusal.Unproven);
    }

    // Only a household's own agents build apps, so the apps server reads the household's agent names on
    // the call's token, and the token's household is the one answered.
    [Fact]
    public async Task TheAppsServer_ReadsTheHouseholdsAgentNames_OnTheCallToken()
    {
        await using var server = await StartAsync();
        var (household, person) = await server.SeedHouseholdAsync("Casa", "Ana");

        var agents = await AskAsync<HouseholdConfigAnswer<HouseholdAgentNames>>(server, Apps, HouseholdConfigProtocol.AgentNamesView,
            new HouseholdConfigQuery(CallToken: CallToken("mcp-apps", household, person)));
        var anotherServers = await PostAsync(server, Apps, HouseholdConfigProtocol.AgentNamesView,
            new HouseholdConfigQuery(CallToken: CallToken("mcp-scheduling", household, person)));

        agents.Section.Agents.Select(a => a.Id).ShouldBe(["jonas", "sugary"]);
        (await RefusalAsync(anotherServers, HttpStatusCode.NotFound)).Reason.ShouldBe(HouseholdConfigRefusal.Unproven);
    }

    // Which of the household's built apps are app spaces is the spaces section's word, which the apps
    // server reads as the hub does: on a call's token (deleting an app is refused while it is one) and on
    // the `apps` assertion of the person viewing an app's origin (every member may open one). An assertion
    // for another channel proves nothing to it.
    [Fact]
    public async Task TheAppsServer_ReadsTheHouseholdsSpaces_OnTheCallTokenAndItsOwnAssertion()
    {
        await using var server = await StartAsync();
        var (household, person) = await server.SeedHouseholdAsync("Casa", "Ana");
        await SetAsync(server, household, HouseholdSections.Spaces, """
            { "spaces": [ { "slug": "default", "name": "Main" }, { "slug": "glucose", "name": "Glucose", "appId": "a1b2c3", "order": 1 } ] }
            """);
        var assertions = server.Service<Assertions>();

        var onTheCall = await AskAsync<HouseholdConfigAnswer<SpacesSection>>(server, Apps, HouseholdConfigProtocol.SpacesView,
            new HouseholdConfigQuery(CallToken: CallToken("mcp-apps", household, person)));
        var onTheApp = await AskAsync<HouseholdConfigAnswer<SpacesSection>>(server, Apps, HouseholdConfigProtocol.SpacesView,
            new HouseholdConfigQuery(Assertion: assertions.OfGuest(household, AppChannels.Apps)));
        var onTheHub = await PostAsync(server, Apps, HouseholdConfigProtocol.SpacesView,
            new HouseholdConfigQuery(Assertion: assertions.OfGuest(household, "signalr")));

        onTheCall.Section.Spaces.Select(s => s.AppId).ShouldBe([null, "a1b2c3"]);
        onTheApp.Section.Spaces.ShouldBe(onTheCall.Section.Spaces);
        (await RefusalAsync(onTheHub, HttpStatusCode.NotFound)).Reason.ShouldBe(HouseholdConfigRefusal.Unproven);
    }

    // An app's daily cap is its household's word: the apps server reads the app asks section on the `apps`
    // assertion of the person asking (and on a call's token, for a check's asks), an assertion for another
    // channel proving nothing to it; no other server reads it.
    [Fact]
    public async Task TheAppsServer_ReadsTheHouseholdsAppAsks_OnTheCallTokenAndItsOwnAssertion()
    {
        await using var server = await StartAsync();
        var (household, person) = await server.SeedHouseholdAsync("Casa", "Ana");
        await SetAsync(server, household, HouseholdSections.AppAsks, """{ "dailyCap": 20, "apps": { "a1b2c3": 5 } }""");
        var assertions = server.Service<Assertions>();

        var onTheApp = await AskAsync<HouseholdConfigAnswer<AppAsksSection>>(server, Apps, HouseholdConfigProtocol.AppAsksView,
            new HouseholdConfigQuery(Assertion: assertions.OfGuest(household, AppChannels.Apps)));
        var onTheCall = await AskAsync<HouseholdConfigAnswer<AppAsksSection>>(server, Apps, HouseholdConfigProtocol.AppAsksView,
            new HouseholdConfigQuery(CallToken: CallToken("mcp-apps", household, person)));
        var onTheHub = await PostAsync(server, Apps, HouseholdConfigProtocol.AppAsksView,
            new HouseholdConfigQuery(Assertion: assertions.OfGuest(household, "signalr")));
        var theHubs = await PostAsync(server, SignalR, HouseholdConfigProtocol.AppAsksView,
            new HouseholdConfigQuery(Assertion: assertions.OfGuest(household, "signalr")));

        onTheApp.Section.DailyCap.ShouldBe(20);
        onTheApp.Section.Apps.ShouldBe(new Dictionary<string, int> { ["a1b2c3"] = 5 });
        onTheCall.Section.LimitOf("a1b2c3", 200).ShouldBe(5);
        (await RefusalAsync(onTheHub, HttpStatusCode.NotFound)).Reason.ShouldBe(HouseholdConfigRefusal.Unproven);
        theHubs.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    // A built app notifies nobody while its household's apps feature is off, with no agent asked: the apps
    // server reads that one switch on the `apps` assertion of the person it is about to tell, and nothing
    // else of the features; off for a household that saved none. No other server reads it.
    [Fact]
    public async Task TheAppsServer_ReadsWhetherTheAppsFeatureIsOn_AndNothingElseOfTheFeatures()
    {
        await using var server = await StartAsync();
        var household = await server.SeedHouseholdAsync("Casa");
        var assertions = server.Service<Assertions>();
        var onTheApp = new HouseholdConfigQuery(Assertion: assertions.OfGuest(household, AppChannels.Apps));

        var before = await AskAsync<HouseholdConfigAnswer<AppsFeature>>(server, Apps, HouseholdConfigProtocol.AppsFeatureView, onTheApp);
        await SetAsync(server, household, HouseholdSections.Features, """{ "apps": true, "sugary": false }""");
        var after = await RawAsync(server, Apps, HouseholdConfigProtocol.AppsFeatureView, onTheApp);
        var onTheHub = await PostAsync(server, Apps, HouseholdConfigProtocol.AppsFeatureView,
            new HouseholdConfigQuery(Assertion: assertions.OfGuest(household, "signalr")));

        before.Section.On.ShouldBeFalse();
        var section = JsonNode.Parse(after)!["section"]!.AsObject();
        section.Select(field => field.Key).ShouldBe(["on"]);
        section["on"]!.GetValue<bool>().ShouldBeTrue();
        (await RefusalAsync(onTheHub, HttpStatusCode.NotFound)).Reason.ShouldBe(HouseholdConfigRefusal.Unproven);
    }

    // Sugary opens another person's log to a reader an owner granted it, so on the agent's call token it
    // reads the household's people — each one's id, name, whether they read everyone's log and whether
    // Sugary is on for them, nobody disabled — and decides itself. The same for everybody in the household, since the reader keeps it
    // per household.
    [Fact]
    public async Task Sugary_ReadsTheHouseholdsSugaryPeople_OnTheCallToken()
    {
        await using var server = await StartAsync();
        var (household, ana) = await server.SeedHouseholdAsync("Casa", "Ana");
        var bea = await server.SeedPersonAsync(household, "Bea");
        var gone = await server.SeedPersonAsync(household, "Gone");
        var (elsewhere, _) = await server.SeedHouseholdAsync("Lejos", "Stranger");
        var members = server.Service<MemberStore>();
        await members.SetReadsSugaryLogsAsync(household, ana, true, CancellationToken.None);
        await members.SetUsesSugaryAsync(household, bea, true, CancellationToken.None);
        await members.DisableAsync(household, gone, CancellationToken.None);

        var people = await AskAsync<HouseholdConfigAnswer<HouseholdSugaryPeople>>(server, Sugary,
            HouseholdConfigProtocol.SugaryPeopleView, new HouseholdConfigQuery(CallToken: CallToken("mcp-sugary", household, bea)));
        var anotherServers = await PostAsync(server, Sugary, HouseholdConfigProtocol.SugaryPeopleView,
            new HouseholdConfigQuery(CallToken: CallToken("mcp-scheduling", household, bea)));

        people.HouseholdId.ShouldBe(household);
        people.Section.People.ShouldBe([
            new SugaryPerson(ana, "Ana", ReadsEveryLog: true, UsesSugary: false),
            new SugaryPerson(bea, "Bea", ReadsEveryLog: false, UsesSugary: true)
        ]);
        (await RefusalAsync(anotherServers, HttpStatusCode.NotFound)).Reason.ShouldBe(HouseholdConfigRefusal.Unproven);
        elsewhere.ShouldNotBe(household);
    }

    // The app asks who uses Sugary on the assertion its request carried, which names no call: the same
    // people as on a call token, refused on another channel's assertion.
    [Fact]
    public async Task Sugary_ReadsTheHouseholdsSugaryPeople_OnTheAppsAssertion()
    {
        await using var server = await StartAsync();
        var (household, ana) = await server.SeedHouseholdAsync("Casa", "Ana");
        await server.Service<MemberStore>().SetUsesSugaryAsync(household, ana, true, CancellationToken.None);
        var assertions = server.Service<Assertions>();

        var people = await AskAsync<HouseholdConfigAnswer<HouseholdSugaryPeople>>(server, Sugary,
            HouseholdConfigProtocol.SugaryPeopleView, new HouseholdConfigQuery(Assertion: assertions.OfGuest(household, "sugary")));
        var onTheHub = await PostAsync(server, Sugary, HouseholdConfigProtocol.SugaryPeopleView,
            new HouseholdConfigQuery(Assertion: assertions.OfGuest(household, "signalr")));

        people.Section.People.ShouldBe([new SugaryPerson(ana, "Ana", ReadsEveryLog: false, UsesSugary: true)]);
        (await RefusalAsync(onTheHub, HttpStatusCode.NotFound)).Reason.ShouldBe(HouseholdConfigRefusal.Unproven);
    }

    // Sugary's poller, watch engine and pen reminders wake for nobody's request, so no call or assertion
    // proves a household to them: they ask on Sugary's credential alone which households turn Sugary off
    // and whom it is off for, and are told those ids and nothing else. A household that never saved its
    // features has Sugary on.
    [Fact]
    public async Task Sugary_IsToldWhichHouseholdsTurnItOff_AndNothingElse()
    {
        await using var server = await StartAsync();
        var off = await server.SeedHouseholdAsync("Off");
        var on = await server.SeedHouseholdAsync("On");
        var never = await server.SeedHouseholdAsync("Never saved");
        var ana = await server.SeedPersonAsync(on, "Ana");
        var bea = await server.SeedPersonAsync(on, "Bea");
        await server.Service<MemberStore>().SetUsesSugaryAsync(on, bea, true, CancellationToken.None);
        await SetAsync(server, off, HouseholdSections.Features, """{ "sugary": false }""");
        await SetAsync(server, on, HouseholdSections.Features, """{ "memory": false }""");
        await SetAsync(server, off, HouseholdSections.Keys, _keys);

        var body = await RawAsync(server, Sugary, HouseholdConfigProtocol.SugaryOffView, new HouseholdConfigQuery());
        var answer = JsonSerializer.Deserialize<HouseholdsWithSugaryOff>(body, JsonSerializerOptions.Web)!;

        answer.Households.ShouldBe([off]);
        answer.Households.ShouldNotContain(never);
        answer.People!.ShouldContain(new Account(on, ana));
        answer.People!.ShouldNotContain(new Account(on, bea));
        foreach (var secret in new[] { OpenRouterKey, IdealistaKey, JackToken, "Off", "Ana" })
        {
            body.ShouldNotContain(secret);
        }
    }

    private const string BraveKey = "BSA-brave-key-of-the-household";

    // A kit's web search holds no deployment secret: its tunnel's credential says which server of which
    // household asks, and the call token it was handed must be signed for that very server.
    [Fact]
    public async Task AHouseholdsWebSearch_ReadsItsOwnBraveKey_OnItsTunnelCredentialAndCallToken()
    {
        await using var server = await StartAsync();
        var (household, person) = await server.SeedHouseholdAsync("Casa", "Ana");
        await SetAsync(server, household, HouseholdSections.Keys, $$"""{ "braveSearch": { "apiKey": "{{BraveKey}}" } }""");
        var credential = await server.MintTunnelCredentialAsync(household, HouseholdServerNames.WebSearch);

        var answer = await AskAsync<HouseholdConfigAnswer<BraveSearchKey>>(server, credential.Credential,
            HouseholdConfigProtocol.BraveSearchView,
            new HouseholdConfigQuery(CallToken: WebSearchToken(household, household, person)));

        answer.HouseholdId.ShouldBe(household);
        answer.Section.ShouldBe(new BraveSearchKey(BraveKey));
    }

    // The credential and the token must agree: one household's stolen credential does not open another's
    // key with a token of that other household, nor does a token signed for a different server.
    [Fact]
    public async Task AWebSearchCredential_OpensNoOtherHouseholdsKey_AndNoTokenSignedForAnotherServer()
    {
        await using var server = await StartAsync();
        var (household, person) = await server.SeedHouseholdAsync("Casa", "Ana");
        var (other, stranger) = await server.SeedHouseholdAsync("Otra", "Bea");
        await SetAsync(server, other, HouseholdSections.Keys, $$"""{ "braveSearch": { "apiKey": "{{BraveKey}}" } }""");
        var credential = (await server.MintTunnelCredentialAsync(household, HouseholdServerNames.WebSearch)).Credential;

        foreach (var token in new[]
                 {
                     WebSearchToken(other, other, stranger),
                     WebSearchToken(household, other, stranger),
                     CallToken("mcp-idealista", household, person)
                 })
        {
            var response = await PostAsync(server, credential, HouseholdConfigProtocol.BraveSearchView,
                new HouseholdConfigQuery(CallToken: token));

            (await RefusalAsync(response, HttpStatusCode.NotFound)).Reason.ShouldBe(HouseholdConfigRefusal.Unproven);
            (await response.Content.ReadAsStringAsync()).ShouldNotContain(BraveKey);
        }
    }

    [Theory]
    [InlineData(HouseholdServerNames.Voice)]
    [InlineData("printer")]
    [InlineData("vault")]
    public async Task AnotherOfTheHouseholdsServers_IsRefusedTheBraveKey(string serverName)
    {
        await using var server = await StartAsync();
        var (household, person) = await server.SeedHouseholdAsync("Casa", "Ana");
        await SetAsync(server, household, HouseholdSections.Keys, $$"""{ "braveSearch": { "apiKey": "{{BraveKey}}" } }""");
        var credential = await server.MintTunnelCredentialAsync(household, serverName);

        var response = await PostAsync(server, credential.Credential, HouseholdConfigProtocol.BraveSearchView,
            new HouseholdConfigQuery(CallToken: WebSearchToken(household, household, person)));

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    // Its credential is good for that one view: no other section, and none of voice's people.
    [Theory]
    [InlineData(HouseholdConfigProtocol.IdealistaView)]
    [InlineData(HouseholdConfigProtocol.SettingsView)]
    [InlineData(HouseholdConfigProtocol.AgentView)]
    [InlineData(HouseholdConfigProtocol.TelegramBotsView)]
    public async Task AWebSearchCredential_ReadsNoOtherView(string view)
    {
        await using var server = await StartAsync();
        var (household, person) = await server.SeedHouseholdAsync("Casa", "Ana");
        await SetAsync(server, household, HouseholdSections.Keys, _keys);
        var credential = await server.MintTunnelCredentialAsync(household, HouseholdServerNames.WebSearch);

        var response = await PostAsync(server, credential.Credential, view,
            new HouseholdConfigQuery(CallToken: WebSearchToken(household, household, person)));

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("/accounts/internal/resolve", """{ "channel": "voice", "identity": "ana" }""")]
    [InlineData("/accounts/internal/guest", """{ "channel": "voice" }""")]
    public async Task AWebSearchCredential_MintsNoVoiceAssertion(string path, string body)
    {
        await using var server = await StartAsync();
        var (household, _) = await server.SeedHouseholdAsync("Casa", "Ana");
        var credential = await server.MintTunnelCredentialAsync(household, HouseholdServerNames.WebSearch);
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("Authorization", SharedSecret.Header(credential.Credential));

        (await server.Client().SendAsync(request)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    public static TheoryData<string, string> AnotherServersViews => new()
    {
        { Scheduling, HouseholdConfigProtocol.IdealistaView },
        { Scheduling, HouseholdConfigProtocol.AgentView },
        { Idealista, HouseholdConfigProtocol.AgentView },
        { Idealista, HouseholdConfigProtocol.SettingsView },
        { Telegram, HouseholdConfigProtocol.AgentView },
        { Telegram, HouseholdConfigProtocol.IdealistaView },
        { SignalR, HouseholdConfigProtocol.TelegramBotsView },
        { Idealista, HouseholdConfigProtocol.AgentNamesView },
        { Agent, HouseholdConfigProtocol.IdealistaView },
        { Agent, HouseholdConfigProtocol.BraveSearchView },
        { Idealista, HouseholdConfigProtocol.BraveSearchView },
        { Sugary, HouseholdConfigProtocol.BraveSearchView },
        { Agent, HouseholdConfigProtocol.TelegramBotsView },
        { Scheduling, HouseholdConfigProtocol.SugaryPeopleView },
        { SignalR, HouseholdConfigProtocol.SugaryPeopleView },
        { Agent, HouseholdConfigProtocol.SugaryPeopleView },
        { Scheduling, HouseholdConfigProtocol.SugaryOffView },
        { Telegram, HouseholdConfigProtocol.SugaryOffView },
        { Agent, HouseholdConfigProtocol.SugaryOffView },
        { SignalR, HouseholdConfigProtocol.AppsFeatureView },
        { Agent, HouseholdConfigProtocol.AppsFeatureView },
        { Sugary, HouseholdConfigProtocol.AppsFeatureView },
        { Scheduling, HouseholdConfigProtocol.AppsFeatureView },
        { Apps, HouseholdConfigProtocol.SettingsView },
        { Apps, HouseholdConfigProtocol.IdealistaView }
    };

    [Theory]
    [MemberData(nameof(AnotherServersViews))]
    public async Task ACallerAskingForAnotherServersView_Is403(string credential, string view)
    {
        await using var server = await StartAsync();
        var (household, person) = await server.SeedHouseholdAsync("Casa", "Ana");
        await SetAsync(server, household, HouseholdSections.Keys, _keys);

        var response = await PostAsync(server, credential, view,
            new HouseholdConfigQuery(CallToken: CallToken("mcp-idealista", household, person)));

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).ShouldNotContain(IdealistaKey);
    }

    [Fact]
    public async Task ACallerPresentingNoKnownCredential_Is401()
    {
        await using var server = await StartAsync();
        var household = await server.SeedHouseholdAsync("Casa");

        var response = await PostAsync(server, "nobody's", HouseholdConfigProtocol.AgentView,
            new HouseholdConfigQuery(household, AgentToken()));

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    // The household is whichever the call the server is serving was signed for, never one it names:
    // a leaked server credential holding no such token reads nothing of anyone's.
    [Fact]
    public async Task ASharedServer_IsAnsweredTheHouseholdItsCallTokenNames_AndCannotNameAnother()
    {
        await using var server = await StartAsync();
        var (madrid, ana) = await server.SeedHouseholdAsync("Madrid", "Ana");
        var (canarias, _) = await server.SeedHouseholdAsync("Canarias", "Luis");
        await SetAsync(server, madrid, HouseholdSections.Settings, """{ "name": "Madrid", "timeZone": "Europe/Madrid" }""");
        await SetAsync(server, canarias, HouseholdSections.Settings, """{ "name": "Canarias", "timeZone": "Atlantic/Canary" }""");

        var answered = await AskAsync<HouseholdConfigAnswer<HouseholdSettings>>(server, Scheduling, HouseholdConfigProtocol.SettingsView,
            new HouseholdConfigQuery(CallToken: CallToken("mcp-scheduling", madrid, ana)));
        var naming = await PostAsync(server, Scheduling, HouseholdConfigProtocol.SettingsView,
            new HouseholdConfigQuery(canarias, CallToken("mcp-scheduling", madrid, ana)));
        var unproven = await PostAsync(server, Scheduling, HouseholdConfigProtocol.SettingsView,
            new HouseholdConfigQuery(canarias));

        answered.ShouldBe(new HouseholdConfigAnswer<HouseholdSettings>(
            madrid, new HouseholdSettings { Name = "Madrid", TimeZone = "Europe/Madrid" }));
        (await RefusalAsync(naming, HttpStatusCode.BadRequest)).Reason.ShouldBe(HouseholdConfigRefusal.BadQuery);
        (await RefusalAsync(unproven, HttpStatusCode.BadRequest)).Reason.ShouldBe(HouseholdConfigRefusal.BadQuery);
    }

    public static TheoryData<string, string> TokensThatProveNothing => new()
    {
        // Signed by the agent for another server: that server's, not this one's.
        { "another server's", "WrongAudience" },
        // Signed by a key the agent does not publish.
        { "forged", "UnknownKey" },
        // The agent's own plumbing, which acts for no household.
        { "nobody's", "names nobody" },
        { "garbage", "Malformed" }
    };

    [Theory]
    [MemberData(nameof(TokensThatProveNothing))]
    public async Task ACallTokenThatDoesNotProveTheHousehold_IsRefusedAsUnproven(string kind, string why)
    {
        await using var server = await StartAsync();
        var (household, person) = await server.SeedHouseholdAsync("Casa", "Ana");
        await SetAsync(server, household, HouseholdSections.Keys, _keys);
        var token = kind switch
        {
            "another server's" => CallToken("mcp-scheduling", household, person),
            "forged" => new TokenSigner(TestSigningKeys.Store(TestSigningKeys.Accounts)).Sign(
                IdentityClaims.Person(person, household, "signalr", ["owner"])
                    .Stamped(TokenIssuers.Agent, "mcp-idealista", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(2))),
            "nobody's" => McpTestSecret.CallTokens.For(IdentityClaims.Nobody("signalr"), "mcp-idealista"),
            _ => "not.a.token"
        };

        var response = await PostAsync(server, Idealista, HouseholdConfigProtocol.IdealistaView, new HouseholdConfigQuery(CallToken: token));

        var refusal = await RefusalAsync(response, HttpStatusCode.NotFound);
        refusal.Reason.ShouldBe(HouseholdConfigRefusal.Unproven);
        refusal.Detail.ShouldContain(why);
        (await response.Content.ReadAsStringAsync()).ShouldNotContain(IdealistaKey);
    }

    // A schedule fires with no call behind it: the delegation the agent signed for its last write is
    // what names its household, to the scheduling server alone and for a schedule alone.
    [Fact]
    public async Task AScheduleDelegation_ProvesTheHouseholdToTheSchedulingServerAlone()
    {
        await using var server = await StartAsync();
        var (household, person) = await server.SeedHouseholdAsync("Casa", "Ana");
        await SetAsync(server, household, HouseholdSections.Settings, """{ "name": "Casa", "timeZone": "Asia/Tokyo" }""");
        await SetAsync(server, household, HouseholdSections.Keys, _keys);
        var account = new Account(household, person);
        var schedule = TestDelegations.For(account, "signalr", new DelegatedObject(DelegatedObject.Schedule, "nightly", "{}"));
        var watch = TestDelegations.For(account, "signalr", new DelegatedObject(DelegatedObject.Watch, "nightly", "{}"));

        var answered = await AskAsync<HouseholdConfigAnswer<HouseholdSettings>>(server, Scheduling, HouseholdConfigProtocol.SettingsView,
            new HouseholdConfigQuery(Delegation: schedule));
        var aWatch = await PostAsync(server, Scheduling, HouseholdConfigProtocol.SettingsView, new HouseholdConfigQuery(Delegation: watch));
        var toIdealista = await PostAsync(server, Idealista, HouseholdConfigProtocol.IdealistaView, new HouseholdConfigQuery(Delegation: schedule));
        var twoProofs = await PostAsync(server, Scheduling, HouseholdConfigProtocol.SettingsView,
            new HouseholdConfigQuery(CallToken: CallToken("mcp-scheduling", household, person), Delegation: schedule));

        answered.ShouldBe(new HouseholdConfigAnswer<HouseholdSettings>(household, new HouseholdSettings { Name = "Casa", TimeZone = "Asia/Tokyo" }));
        (await RefusalAsync(aWatch, HttpStatusCode.NotFound)).Reason.ShouldBe(HouseholdConfigRefusal.Unproven);
        (await RefusalAsync(toIdealista, HttpStatusCode.BadRequest)).Reason.ShouldBe(HouseholdConfigRefusal.BadQuery);
        (await toIdealista.Content.ReadAsStringAsync()).ShouldNotContain(IdealistaKey);
        (await RefusalAsync(twoProofs, HttpStatusCode.BadRequest)).Reason.ShouldBe(HouseholdConfigRefusal.BadQuery);
    }

    // The chat hub holds the accounts service's assertion of its connection's person, not a call token.
    [Fact]
    public async Task AnAssertion_ProvesTheHouseholdOnTheAskersOwnChannelAlone()
    {
        await using var server = await StartAsync();
        var household = await server.SeedHouseholdAsync("Casa");
        await SetAsync(server, household, HouseholdSections.Spaces,
            """{ "spaces": [ { "slug": "default", "name": "Cocina", "accentColor": "#00aa00", "defaultAgent": "chef" } ] }""");
        var assertions = server.Service<Assertions>();

        var spaces = await AskAsync<HouseholdConfigAnswer<SpacesSection>>(server, SignalR, HouseholdConfigProtocol.SpacesView,
            new HouseholdConfigQuery(Assertion: assertions.OfGuest(household, "signalr")));
        var telegrams = await PostAsync(server, SignalR, HouseholdConfigProtocol.SpacesView,
            new HouseholdConfigQuery(Assertion: assertions.OfGuest(household, "telegram")));

        spaces.HouseholdId.ShouldBe(household);
        spaces.Section.Spaces.ShouldBe([
            new HouseholdSpace { Slug = "default", Name = "Cocina", AccentColor = "#00aa00", DefaultAgent = "chef" }
        ]);
        (await RefusalAsync(telegrams, HttpStatusCode.NotFound)).Reason.ShouldBe(HouseholdConfigRefusal.Unproven);
    }

    // The chat hub names a household's people for the topic list's person filter, on its connection's
    // assertion: everyone, in the order they joined — a disabled member's topics are still listed, so
    // they are too — and never anyone of another household.
    [Fact]
    public async Task TheChatHub_ReadsTheNamesOfTheHouseholdsPeople()
    {
        await using var server = await StartAsync();
        var (household, ana) = await server.SeedHouseholdAsync("Casa", "Ana");
        var bea = await server.SeedPersonAsync(household, "Bea");
        await server.SeedHouseholdAsync("Lejos", "Stranger");
        await server.Service<MemberStore>().DisableAsync(household, bea, CancellationToken.None);
        var assertions = server.Service<Assertions>();

        var people = await AskAsync<HouseholdConfigAnswer<HouseholdMemberNames>>(server, SignalR,
            HouseholdConfigProtocol.MemberNamesView, new HouseholdConfigQuery(Assertion: assertions.OfGuest(household, "signalr")));
        var sugarys = await PostAsync(server, Sugary, HouseholdConfigProtocol.MemberNamesView,
            new HouseholdConfigQuery(Assertion: assertions.OfGuest(household, "sugary")));

        people.HouseholdId.ShouldBe(household);
        people.Section.People.ShouldBe([new HouseholdMemberName(ana, "Ana"), new HouseholdMemberName(bea, "Bea")]);
        sugarys.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    // The shared Telegram bot lists and switches among a household's agents for a chat, so it reads
    // their ids and names — and nothing else of their definitions — on the assertion of the person
    // asking. A household that saved no agents lists the two templates it runs.
    [Fact]
    public async Task TheTelegramBot_ReadsTheNamesOfTheAgentsOfThePersonsHousehold()
    {
        await using var server = await StartAsync();
        var named = await server.SeedHouseholdAsync("Casa");
        var fresh = await server.SeedHouseholdAsync("Nueva");
        await SetAsync(server, named, HouseholdSections.Agents, """
            {
              "defaultAgent": "chef",
              "agents": [
                { "id": "chef", "template": "jonas", "name": "Chef", "customInstructions": "Cook." },
                { "id": "sweet", "template": "sugary", "name": "Dulce" }
              ]
            }
            """);
        var assertions = server.Service<Assertions>();

        var agents = await AskAsync<HouseholdConfigAnswer<HouseholdAgentNames>>(server, Telegram, HouseholdConfigProtocol.AgentNamesView,
            new HouseholdConfigQuery(Assertion: assertions.OfGuest(named, "telegram")));
        var starting = await AskAsync<HouseholdConfigAnswer<HouseholdAgentNames>>(server, Telegram, HouseholdConfigProtocol.AgentNamesView,
            new HouseholdConfigQuery(Assertion: assertions.OfGuest(fresh, "telegram")));
        var raw = await RawAsync(server, Telegram, HouseholdConfigProtocol.AgentNamesView,
            new HouseholdConfigQuery(Assertion: assertions.OfGuest(named, "telegram")));

        agents.HouseholdId.ShouldBe(named);
        agents.Section.DefaultAgent.ShouldBe("chef");
        agents.Section.Agents.Select(a => (a.Id, a.Name)).ShouldBe([("chef", "Chef"), ("sweet", "Dulce")]);
        raw.ShouldNotContain("Cook.");
        starting.Section.DefaultAgent.ShouldBe("jonas");
        starting.Section.Agents.Select(a => a.Id).ShouldBe(["jonas", "sugary"]);
    }

    // The chat client's picker is its household's agents: the chat hub reads them on the assertion of
    // the connection's person on its own channel, each with what the picker shows of it — its name,
    // its description, the model and effort it runs on — and none of its custom instructions.
    [Fact]
    public async Task TheChatHub_ReadsTheAgentsOfThePersonsHouseholdAsThePickerShowsThem()
    {
        await using var server = await StartAsync();
        var household = await server.SeedHouseholdAsync("Casa");
        await SetAsync(server, household, HouseholdSections.Agents, """
            { "agents": [ { "id": "chef", "template": "jonas", "name": "Chef", "customInstructions": "Cook." } ] }
            """);
        var assertions = server.Service<Assertions>();
        var jonas = AgentTemplates.Named(AgentTemplates.Jonas)!;

        var agents = await AskAsync<HouseholdConfigAnswer<HouseholdAgentNames>>(server, SignalR, HouseholdConfigProtocol.AgentNamesView,
            new HouseholdConfigQuery(Assertion: assertions.OfGuest(household, "signalr")));
        var onTelegram = await PostAsync(server, SignalR, HouseholdConfigProtocol.AgentNamesView,
            new HouseholdConfigQuery(Assertion: assertions.OfGuest(household, "telegram")));
        var raw = await RawAsync(server, SignalR, HouseholdConfigProtocol.AgentNamesView,
            new HouseholdConfigQuery(Assertion: assertions.OfGuest(household, "signalr")));

        agents.HouseholdId.ShouldBe(household);
        agents.Section.Agents.ShouldBe([
            new HouseholdAgentName("chef", "Chef", jonas.Description, jonas.Model, jonas.ReasoningEffort)
        ]);
        raw.ShouldNotContain("Cook.");
        (await RefusalAsync(onTelegram, HttpStatusCode.NotFound)).Reason.ShouldBe(HouseholdConfigRefusal.Unproven);
    }

    // The agent signs every proof there is, so it names the household itself — for a turn, the
    // household of the identity it verified; for dreaming and memory extraction, the one the work
    // carries — and proves only that it is the agent: its credential here is SexyTime's server's too.
    [Fact]
    public async Task TheAgent_NamesAnyHousehold_ButOnlyWithATokenOfItsOwn()
    {
        await using var server = await StartAsync();
        var household = await server.SeedHouseholdAsync("Casa");
        await SetAsync(server, household, HouseholdSections.Keys, _keys);

        var signed = await AskAsync<AgentHouseholdConfig>(server, Agent, HouseholdConfigProtocol.AgentView,
            new HouseholdConfigQuery(household, AgentToken()));
        var unsigned = await PostAsync(server, Agent, HouseholdConfigProtocol.AgentView, new HouseholdConfigQuery(household));
        var anotherAudience = await PostAsync(server, Agent, HouseholdConfigProtocol.AgentView,
            new HouseholdConfigQuery(household, McpTestSecret.CallTokens.For(IdentityClaims.Nobody("signalr"), "mcp-idealista")));

        signed.OpenRouterApiKey.ShouldBe(OpenRouterKey);
        foreach (var refused in new[] { unsigned, anotherAudience })
        {
            (await RefusalAsync(refused, HttpStatusCode.NotFound)).Reason.ShouldBe(HouseholdConfigRefusal.Unproven);
            (await refused.Content.ReadAsStringAsync()).ShouldNotContain(OpenRouterKey);
        }
    }

    [Fact]
    public async Task AHouseholdThisServiceDoesNotKeep_IsRefusedAsUnknown()
    {
        await using var server = await StartAsync();
        const string stranger = "0123456789abcdef0123456789abcdef";

        var byId = await PostAsync(server, Agent, HouseholdConfigProtocol.AgentView, new HouseholdConfigQuery(stranger, AgentToken()));
        var byToken = await PostAsync(server, Scheduling, HouseholdConfigProtocol.SettingsView,
            new HouseholdConfigQuery(CallToken: CallToken("mcp-scheduling", stranger, "fedcba9876543210fedcba9876543210")));

        (await RefusalAsync(byId, HttpStatusCode.NotFound)).Reason.ShouldBe(HouseholdConfigRefusal.UnknownHousehold);
        (await RefusalAsync(byToken, HttpStatusCode.NotFound)).Reason.ShouldBe(HouseholdConfigRefusal.UnknownHousehold);
    }

    // Which of its own servers a household set up: a server name it holds a live tunnel credential
    // for, each once — a revoked one's name is gone, and a machine's credential never names one.
    [Fact]
    public async Task TheAgentsView_NamesTheOwnServersTheHouseholdHoldsALiveCredentialFor()
    {
        await using var server = await StartAsync();
        var household = await server.SeedHouseholdAsync("Casa");
        var credentials = server.Service<TunnelCredentialStore>();
        await credentials.MintAsync(household, "vault", CancellationToken.None);
        await credentials.MintAsync(household, "vault", CancellationToken.None);
        await credentials.MintAsync(household, "websearch", CancellationToken.None);
        var printer = await credentials.MintAsync(household, "printer", CancellationToken.None);
        await credentials.MintAsync(household, OutpostServerName.For("vault"), CancellationToken.None);
        await credentials.RevokeAsync(printer!.Id, CancellationToken.None);
        var other = await server.SeedHouseholdAsync("Otra");
        await credentials.MintAsync(other, "sandbox", CancellationToken.None);

        (await AgentViewAsync(server, household)).OwnServers.ShouldBe(["vault", "websearch"]);
        (await AgentViewAsync(server, other)).OwnServers.ShouldBe(["sandbox"]);
    }

    // Setting a server up or revoking it changes what the agent's view names, so each is announced as
    // a save is: the agent's next turn reads the view again rather than within its cache's lifetime.
    [Fact]
    public async Task MintingAndRevokingATunnelCredential_AreEachAnnouncedToEveryReader()
    {
        await using var server = await StartAsync();
        var household = await server.SeedHouseholdAsync("Casa");
        var heard = await ListenAsync(household);
        var credentials = server.Service<TunnelCredentialStore>();

        var minted = await credentials.MintAsync(household, "vault", CancellationToken.None);
        await Eventually.Until(() => heard.Count == 1, "the mint's announcement");
        await credentials.RevokeAsync(minted!.Id, household, CancellationToken.None);
        await Eventually.Until(() => heard.Count == 2, "the revocation's announcement");

        heard.ShouldAllBe(saved => saved == new HouseholdConfigSaved(household, HouseholdConfigProtocol.OwnServersChanged));
    }

    [Fact]
    public async Task TheHomeHousehold_IsSaidToBeTheHome()
    {
        await using var server = await StartAsync();
        var fran = await server.MintOperatorAsync("Fran");

        (await AgentViewAsync(server, fran.TenantId)).IsHome.ShouldBeTrue();
    }

    // The agent's catalogue for its channels, and a turn that acts for nobody, are the home's: it asks
    // for the home by name, before any turn could tell it the home's id, and is answered the home's
    // view under its real id.
    [Fact]
    public async Task TheAgent_AskingForTheHome_IsAnsweredTheHomesView()
    {
        await using var server = await StartAsync();
        var home = (await server.MintOperatorAsync("Fran")).TenantId;

        var config = await AgentViewAsync(server, HouseholdConfigProtocol.HomeHousehold);

        config.HouseholdId.ShouldBe(home);
        config.IsHome.ShouldBeTrue();
    }

    // Dreaming has no call behind it: the agent walks every household and its people, each on that
    // household's key, so it is answered every household at once — the one that has nobody yet too —
    // proving with its own token that it is the agent, and no other caller is answered at all.
    [Fact]
    public async Task TheAgent_IsAnsweredEveryHouseholdAndItsPeople_OnlyWithATokenOfItsOwn()
    {
        await using var server = await StartAsync();
        var fran = await server.MintOperatorAsync("Fran");
        var ana = await server.SeedMemberAsync("Ana");
        var (casa, luis) = await server.SeedHouseholdAsync("Casa", "Luis");
        var empty = await server.SeedHouseholdAsync("Vacía");

        var people = await AskAsync<HouseholdPeople>(server, Agent, HouseholdConfigProtocol.PeopleView,
            new HouseholdConfigQuery(CallToken: AgentToken()));
        var unsigned = await PostAsync(server, Agent, HouseholdConfigProtocol.PeopleView, new HouseholdConfigQuery());
        var naming = await PostAsync(server, Agent, HouseholdConfigProtocol.PeopleView, new HouseholdConfigQuery(casa, AgentToken()));
        var another = await PostAsync(server, Telegram, HouseholdConfigProtocol.PeopleView, new HouseholdConfigQuery(CallToken: AgentToken()));

        people.Households.Select(h => (h.HouseholdId, People: string.Join(",", h.People.Order())))
            .ShouldBe([
                (fran.TenantId, string.Join(",", new[] { fran.UserId, ana }.Order())),
                (casa, luis),
                (empty, "")
            ], ignoreOrder: true);
        (await RefusalAsync(unsigned, HttpStatusCode.NotFound)).Reason.ShouldBe(HouseholdConfigRefusal.Unproven);
        (await RefusalAsync(naming, HttpStatusCode.BadRequest)).Reason.ShouldBe(HouseholdConfigRefusal.BadQuery);
        another.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    // The Telegram server polls every bot from its start, so it is answered every household's at once.
    [Fact]
    public async Task TheTelegramServer_IsAnsweredEveryHouseholdsBots()
    {
        await using var server = await StartAsync();
        var home = (await server.MintOperatorAsync("Fran")).TenantId;
        var casa = await server.SeedHouseholdAsync("Casa");
        await SetAsync(server, home, HouseholdSections.Keys,
            """{ "telegramBots": { "jack": { "token": "1:jack" }, "jonas": { "token": "2:jonas" } } }""");
        await SetAsync(server, casa, HouseholdSections.Keys, """{ "telegramBots": { "jonas": { "token": "3:casa" } } }""");

        var bots = await AskAsync<HouseholdTelegramBots>(server, Telegram, HouseholdConfigProtocol.TelegramBotsView, new { });

        bots.Bots.ShouldBe([
            new HouseholdTelegramBot(home, "jack", "1:jack"),
            new HouseholdTelegramBot(home, "jonas", "2:jonas"),
            new HouseholdTelegramBot(casa, "jonas", "3:casa")
        ], ignoreOrder: true);
    }

    [Fact]
    public async Task ASave_IsAnnouncedToEveryReader()
    {
        await using var server = await StartAsync();
        var household = await server.SeedHouseholdAsync("Casa");
        var heard = await ListenAsync(household);

        var (exit, output) = await SetAsync(server, household, HouseholdSections.Features, """{ "schemaVersion": 1, "memory": false }""");

        exit.ShouldBe(0, output);
        output.ShouldContain("readers were told");
        await Eventually.Until(() => heard.Contains(new HouseholdConfigSaved(household, HouseholdSections.Features)), "the save's announcement");
    }

    [Fact]
    public async Task ASaveWithNoRedisToTellItsReaders_StandsAndSaysSo()
    {
        await using var server = await AccountsServer.StartAsync(s => s with
        {
            Callers = new Dictionary<string, string> { ["agent"] = Agent }
        });
        var household = await server.SeedHouseholdAsync("Casa");

        var (exit, output) = await SetAsync(server, household, HouseholdSections.Features, """{ "memory": false }""");

        exit.ShouldBe(1, output);
        output.ShouldContain("not told");
        (await AgentViewAsync(server, household)).Features.Memory.ShouldBeFalse();
    }

    [Fact]
    public async Task Get_PrintsEverySecretAsSealed_AndNeverItsValue()
    {
        await using var server = await StartAsync();
        var household = await server.SeedHouseholdAsync("Casa");
        await SetAsync(server, household, HouseholdSections.Keys, _keys);

        var (exit, output) = await server.RunAsync(
            AccountsCommand.GetHouseholdConfig, "--household", household, "--section", HouseholdSections.Keys);

        exit.ShouldBe(0, output);
        foreach (var secret in new[] { OpenRouterKey, IdealistaKey, IdealistaSecret, JackToken })
        {
            output.ShouldNotContain(secret);
        }

        var printed = JsonDocument.Parse(output).RootElement;
        printed.GetProperty("openRouter").GetProperty("apiKey").GetProperty("sealed").GetBoolean().ShouldBeTrue();
        printed.GetProperty("telegramBots").GetProperty("jack").GetProperty("token").GetProperty("sealed").GetBoolean().ShouldBeTrue();
    }

    // What get prints can be edited and set again without retyping a key it did not change.
    [Fact]
    public async Task Set_KeepsAStoredSecretWhereTheFileSaysSealed()
    {
        await using var server = await StartAsync();
        var (household, person) = await server.SeedHouseholdAsync("Casa", "Ana");
        await SetAsync(server, household, HouseholdSections.Keys, _keys);
        var printed = JsonNode.Parse((await server.RunAsync(
            AccountsCommand.GetHouseholdConfig, "--household", household, "--section", HouseholdSections.Keys)).Output)!;
        printed["idealista"]!["secret"] = "a-new-idealista-secret";

        var (exit, output) = await SetAsync(server, household, HouseholdSections.Keys, printed.ToJsonString());

        exit.ShouldBe(0, output);
        (await AgentViewAsync(server, household)).OpenRouterApiKey.ShouldBe(OpenRouterKey);
        (await AskAsync<HouseholdConfigAnswer<IdealistaKeys>>(server, Idealista, HouseholdConfigProtocol.IdealistaView,
                new HouseholdConfigQuery(CallToken: CallToken("mcp-idealista", household, person)))).Section
            .ShouldBe(new IdealistaKeys(IdealistaKey, "a-new-idealista-secret"));
        (await AskAsync<HouseholdTelegramBots>(server, Telegram, HouseholdConfigProtocol.TelegramBotsView, new { })).Bots
            .ShouldBe([new HouseholdTelegramBot(household, "jack", JackToken)]);
    }

    public static TheoryData<string, string, string> DocumentsThatAreNotTheirSection => new()
    {
        { HouseholdSections.Settings, """{ "name": "Casa", "timeZone": "Mars/Olympus" }""", "Mars/Olympus" },
        { HouseholdSections.Settings, """{ "name": "Casa", "timezone": "Europe/Madrid", "tz": "x" }""", "tz" },
        { HouseholdSections.Features, """{ "schemaVersion": 99 }""", "schema version 99" },
        { HouseholdSections.Agents, """{ "agents": [ { "id": "jonas" } ] }""", "exactly one" },
        { HouseholdSections.Agents,
            """{ "agents": [ { "id": "jack", "definition": { "id": "jack", "name": "Jack", "model": "m", "mcpServerEndpoints": [], "telegramBotToken": "1:x" } } ] }""",
            "keys section" },
        { HouseholdSections.Agents, """{ "defaultAgent": "nabu", "agents": [] }""", "nabu" },
        { HouseholdSections.Spaces, """{ "spaces": [] }""", "at least one space" },
        { HouseholdSections.Keys, """{ "openRouter": { "apiKey": { "sealed": "AgAAAA==" } } }""", "cannot be set" },
        { HouseholdSections.Keys, """{ "openRouter": { "apiKey": { "sealed": true } } }""", "none is stored" }
    };

    [Theory]
    [MemberData(nameof(DocumentsThatAreNotTheirSection))]
    public async Task Set_RefusesADocumentThatIsNotItsSection_AndSavesNothing(string section, string document, string why)
    {
        await using var server = await StartAsync();
        var household = await server.SeedHouseholdAsync("Casa");

        var (exit, output) = await SetAsync(server, household, section, document);

        exit.ShouldBe(2, output);
        output.ShouldContain("nothing was saved");
        output.ShouldContain(why);
        await using var db = await server.Service<IDbContextFactory<AccountsDbContext>>().CreateDbContextAsync();
        (await db.HouseholdSections.AnyAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task Set_WithASecretAndNoMasterKey_SavesNothing()
    {
        await using var server = await AccountsServer.StartAsync(s => s with { HouseholdConfig = new() });
        var household = await server.SeedHouseholdAsync("Casa");

        var (exit, output) = await SetAsync(server, household, HouseholdSections.Keys, _keys);

        exit.ShouldBe(1, output);
        output.ShouldContain("no master key");
        output.ShouldNotContain(OpenRouterKey);
        await using var db = await server.Service<IDbContextFactory<AccountsDbContext>>().CreateDbContextAsync();
        (await db.HouseholdSections.AnyAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task Set_ForAHouseholdThatDoesNotExist_SavesNothing()
    {
        await using var server = await StartAsync();

        var (exit, output) = await SetAsync(server, "0123456789abcdef0123456789abcdef", HouseholdSections.Features, "{}");

        exit.ShouldBe(1, output);
        output.ShouldContain("no household");
    }

    // A stack being set up — the smoke stack, a test stack — knows its home only as the home, and the
    // operator need not look its id up to configure their own household.
    [Fact]
    public async Task SetAndGet_TheHouseholdCalledHome_IsTheHomeHousehold()
    {
        await using var server = await StartAsync();
        var home = (await server.MintOperatorAsync("Fran")).TenantId;

        var (exit, output) = await SetAsync(server, "home", HouseholdSections.Features, """{ "idealista": true }""");
        var (_, printed) = await server.RunAsync(server.Settings, "",
            AccountsCommand.GetHouseholdConfig, "--household", "home", "--section", HouseholdSections.Features);

        exit.ShouldBe(0, output);
        output.ShouldContain(home);
        (await AgentViewAsync(server, home)).Features.Idealista.ShouldBeTrue();
        printed.ShouldContain("\"idealista\": true");
    }

    // Rotation rewraps each household's data key and touches no sealed field: the stored sections are
    // byte for byte what they were, and open under the new master alone.
    [Fact]
    public async Task RotatingTheMasterKey_RewrapsTheDataKeys_AndEverySecretStillOpens()
    {
        var previous = AccountsServer.MasterKey;
        var current = Convert.ToBase64String(SealingKey.Generate().Export());
        await using var before = await StartAsync(previous);
        var household = await before.SeedHouseholdAsync("Casa");
        await SetAsync(before, household, HouseholdSections.Keys, _keys);
        var sealedBefore = await StoredAsync(before, household, HouseholdSections.Keys);
        var rotated = before.Settings with { HouseholdConfig = new() { MasterKey = current } };

        var (exit, output) = await before.RunAsync(rotated, previous + "\n", AccountsCommand.RewrapHouseholdKeys);
        var rerun = await before.RunAsync(rotated, previous, AccountsCommand.RewrapHouseholdKeys);

        exit.ShouldBe(0, output);
        output.ShouldContain("Rewrapped 1 household data key");
        output.ShouldNotContain(previous);
        rerun.Exit.ShouldBe(0, rerun.Output);
        rerun.Output.ShouldContain("Rewrapped 0 household data key");
        (await StoredAsync(before, household, HouseholdSections.Keys)).ShouldBe(sealedBefore);
        await using (var after = await StartAsync(current, before.Directory))
        {
            (await AgentViewAsync(after, household)).OpenRouterApiKey.ShouldBe(OpenRouterKey);
        }

        // The service still holding the previous key says why it cannot answer rather than guessing.
        var stale = await PostAsync(before, Agent, HouseholdConfigProtocol.AgentView, new HouseholdConfigQuery(household, AgentToken()));
        (await RefusalAsync(stale, HttpStatusCode.ServiceUnavailable)).Reason.ShouldBe(HouseholdConfigRefusal.SecretsUnavailable);
    }

    [Fact]
    public async Task RewrappingWithAKeyThatWrappedNothing_ChangesNothing()
    {
        await using var server = await StartAsync();
        var household = await server.SeedHouseholdAsync("Casa");
        await SetAsync(server, household, HouseholdSections.Keys, _keys);
        var stranger = Convert.ToBase64String(SealingKey.Generate().Export());
        var rotated = server.Settings with { HouseholdConfig = new() { MasterKey = Convert.ToBase64String(SealingKey.Generate().Export()) } };

        var (exit, output) = await server.RunAsync(rotated, stranger, AccountsCommand.RewrapHouseholdKeys);

        exit.ShouldBe(1, output);
        output.ShouldContain("neither");
        (await AgentViewAsync(server, household)).OpenRouterApiKey.ShouldBe(OpenRouterKey);
    }

    private static string AgentToken() =>
        McpTestSecret.CallTokens.For(
            IdentityClaims.Nobody(HouseholdConfigProtocol.AgentTokenChannel), TokenAudiences.HouseholdConfiguration);

    // The agent's call token for one server, acting for a person of the household, as that server
    // was handed it.
    private static string CallToken(string server, string household, string person) =>
        McpTestSecret.CallTokens.For(IdentityClaims.Person(person, household, "signalr", ["owner"]),
            TokenAudiences.CallTo(ServerAddress.Named(server)));

    // The call token for a household's own web search, signed for its tunnelled address.
    private static string WebSearchToken(string serverHousehold, string household, string person) =>
        McpTestSecret.CallTokens.For(IdentityClaims.Person(person, household, "signalr", ["owner"]),
            TokenAudiences.CallTo(ServerAddress.Tunnelled(serverHousehold, HouseholdServerNames.WebSearch)));

    private static async Task<AgentHouseholdConfig> AgentViewAsync(AccountsServer server, string household) =>
        await AskAsync<AgentHouseholdConfig>(server, Agent, HouseholdConfigProtocol.AgentView, new HouseholdConfigQuery(household, AgentToken()));

    private static async Task<T> AskAsync<T>(AccountsServer server, string credential, string view, object query)
    {
        var response = await PostAsync(server, credential, view, query);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>(JsonSerializerOptions.Web))!;
    }

    private static async Task<string> RawAsync(AccountsServer server, string credential, string view, object query)
    {
        var response = await PostAsync(server, credential, view, query);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        return body;
    }

    private static Task<HttpResponseMessage> PostAsync(AccountsServer server, string credential, string view, object query)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, HouseholdConfigProtocol.PathOf(view))
        {
            Content = JsonContent.Create(query)
        };
        request.Headers.TryAddWithoutValidation("Authorization", SharedSecret.Header(credential));
        return server.Client().SendAsync(request);
    }

    private static async Task<HouseholdConfigRefused> RefusalAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(status, body);
        return JsonSerializer.Deserialize<HouseholdConfigRefused>(body, JsonSerializerOptions.Web)!;
    }

    private static Task<(int Exit, string Output)> SetAsync(AccountsServer server, string household, string section, string document) =>
        server.RunAsync(server.Settings, document,
            AccountsCommand.SetHouseholdConfig, "--household", household, "--section", section, "--file", "-");

    private static async Task<string> StoredAsync(AccountsServer server, string household, string section)
    {
        await using var db = await server.Service<IDbContextFactory<AccountsDbContext>>().CreateDbContextAsync();
        return (await db.HouseholdSections.SingleAsync(s => s.TenantId == household && s.Section == section)).Document;
    }

    // Pub/sub ignores the leased database, so a test hears only the saves naming its own household.
    private async Task<ConcurrentBag<HouseholdConfigSaved>> ListenAsync(string household)
    {
        var heard = new ConcurrentBag<HouseholdConfigSaved>();
        await redis.Connection.GetSubscriber().SubscribeAsync(
            RedisChannel.Literal(HouseholdConfigProtocol.SavedChannel),
            (_, message) =>
            {
                var saved = JsonSerializer.Deserialize<HouseholdConfigSaved>(message.ToString(), JsonSerializerOptions.Web)!;
                if (saved.HouseholdId == household)
                {
                    heard.Add(saved);
                }
            });
        return heard;
    }
}