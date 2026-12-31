using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Accounts.Members;
using Accounts.Signing;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.Prompts;
using Domain.Security;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using StackExchange.Redis;

namespace Tests.Integration.Accounts;

public partial class HouseholdConfigurationTests
{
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

    // A timer fires on the calling household's clock, and a message is dated on it.
    [Theory]
    [InlineData(Timers, "mcp-timers")]
    [InlineData(Mail, "mcp-mail")]
    public async Task AServerThatNeedsTheZone_ReadsTheSettingsOfTheHouseholdItsCallTokenNames(string credential, string name)
    {
        await using var server = await StartAsync();
        var (household, person) = await server.SeedHouseholdAsync("Casa", "Ana");
        await SetAsync(server, household, HouseholdSections.Settings, """{ "name": "Casa", "timeZone": "America/New_York" }""");

        var answered = await AskAsync<HouseholdConfigAnswer<HouseholdSettings>>(server, credential, HouseholdConfigProtocol.SettingsView,
            new HouseholdConfigQuery(CallToken: CallToken(name, household, person)));
        var anotherServers = await PostAsync(server, credential, HouseholdConfigProtocol.SettingsView,
            new HouseholdConfigQuery(CallToken: CallToken("mcp-scheduling", household, person)));

        answered.Section.TimeZone.ShouldBe("America/New_York");
        (await RefusalAsync(anotherServers, HttpStatusCode.NotFound)).Reason.ShouldBe(HouseholdConfigRefusal.Unproven);
    }

    // Sugary checks what the person's sugary agent reads before a photo is sent.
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

    // On a call's token, as deleting an app is refused while it is a space, and on the assertion of the
    // person viewing an app's origin, as every member may open one.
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

    // An app's daily cap is its household's word; a check's asks come on a call's token.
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

    // An app's storage limit is its household's word; the agent's writes come on a call's token.
    [Fact]
    public async Task TheAppsServer_ReadsTheHouseholdsAppStorage_OnTheCallTokenAndItsOwnAssertion()
    {
        await using var server = await StartAsync();
        var (household, person) = await server.SeedHouseholdAsync("Casa", "Ana");
        await SetAsync(server, household, HouseholdSections.AppStorage, """{ "apps": { "a1b2c3": 2048 } }""");
        var assertions = server.Service<Assertions>();

        var onTheApp = await AskAsync<HouseholdConfigAnswer<AppStorageSection>>(server, Apps, HouseholdConfigProtocol.AppStorageView,
            new HouseholdConfigQuery(Assertion: assertions.OfGuest(household, AppChannels.Apps)));
        var onTheCall = await AskAsync<HouseholdConfigAnswer<AppStorageSection>>(server, Apps, HouseholdConfigProtocol.AppStorageView,
            new HouseholdConfigQuery(CallToken: CallToken("mcp-apps", household, person)));
        var theHubs = await PostAsync(server, SignalR, HouseholdConfigProtocol.AppStorageView,
            new HouseholdConfigQuery(Assertion: assertions.OfGuest(household, "signalr")));

        onTheApp.Section.Apps.ShouldBe(new Dictionary<string, int> { ["a1b2c3"] = 2048 });
        onTheCall.Section.BytesOf("a1b2c3", 500).ShouldBe(2048L * 1024 * 1024);
        theHubs.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    // A built app notifies nobody while its household's apps feature is off, read on the assertion of the
    // person it is about to tell; off for a household that saved none.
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

    // Sugary opens another person's log to a reader an owner granted it, and decides that itself; the
    // answer is the same for everybody in the household, since the reader keeps it per household.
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

    // Sugary's poller, watch engine and pen reminders wake for nobody's request, so no proof is asked.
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
        var cruz = await server.SeedPersonAsync(on, "Cruz");
        await server.Service<MemberStore>().DisableAsync(on, cruz, CancellationToken.None);
        var (suspended, dani) = await server.SeedHouseholdAsync("Suspended", "Dani");
        await server.ChangeAsync(async db =>
            (await db.Tenants.SingleAsync(t => t.Id == suspended)).SuspendedAt = server.Clock.GetUtcNow());

        var body = await RawAsync(server, Sugary, HouseholdConfigProtocol.SugaryOffView, new HouseholdConfigQuery());
        var answer = JsonSerializer.Deserialize<HouseholdsWithSugaryOff>(body, JsonSerializerOptions.Web)!;

        answer.Households.ShouldBe([off]);
        answer.Households.ShouldNotContain(never);
        answer.People!.ShouldContain(new Account(on, ana));
        answer.People!.ShouldNotContain(new Account(on, bea));
        answer.Stopped!.ShouldBe([new Account(on, cruz), new Account(suspended, dani)], ignoreOrder: true);
        foreach (var secret in new[] { OpenRouterKey, IdealistaKey, JackToken, "Off", "Ana" })
        {
            body.ShouldNotContain(secret);
        }
    }

    // For the topic list's person filter: a disabled member's topics are still listed, so they are too.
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

    // A household that saved no agents lists the two templates it runs.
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

    // It polls every bot from its start.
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
}