using System.Net;
using System.Text;
using Accounts.Signing;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.Tunnel;
using Domain.Security;
using Domain.Security.Signing;
using Shouldly;
using StackExchange.Redis;
using Tests.Integration.Fixtures;

namespace Tests.Integration.Accounts;

public partial class HouseholdConfigurationTests
{
    // A kit's web search holds no deployment secret: its tunnel's credential says which server of which
    // household asks.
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

    private static readonly (string Credential, string View)[] _anotherServersViews =
    [
        (Scheduling, HouseholdConfigProtocol.IdealistaView),
        (Scheduling, HouseholdConfigProtocol.AgentView),
        (Idealista, HouseholdConfigProtocol.AgentView),
        (Idealista, HouseholdConfigProtocol.SettingsView),
        (Telegram, HouseholdConfigProtocol.AgentView),
        (Telegram, HouseholdConfigProtocol.IdealistaView),
        (SignalR, HouseholdConfigProtocol.TelegramBotsView),
        (Idealista, HouseholdConfigProtocol.AgentNamesView),
        (Agent, HouseholdConfigProtocol.IdealistaView),
        (Agent, HouseholdConfigProtocol.BraveSearchView),
        (Idealista, HouseholdConfigProtocol.BraveSearchView),
        (Sugary, HouseholdConfigProtocol.BraveSearchView),
        (Agent, HouseholdConfigProtocol.TelegramBotsView),
        (Scheduling, HouseholdConfigProtocol.SugaryPeopleView),
        (SignalR, HouseholdConfigProtocol.SugaryPeopleView),
        (Agent, HouseholdConfigProtocol.SugaryPeopleView),
        (Scheduling, HouseholdConfigProtocol.SugaryOffView),
        (Telegram, HouseholdConfigProtocol.SugaryOffView),
        (Agent, HouseholdConfigProtocol.SugaryOffView),
        (SignalR, HouseholdConfigProtocol.AppsFeatureView),
        (Agent, HouseholdConfigProtocol.AppsFeatureView),
        (Sugary, HouseholdConfigProtocol.AppsFeatureView),
        (Scheduling, HouseholdConfigProtocol.AppsFeatureView),
        (Apps, HouseholdConfigProtocol.SettingsView),
        (Apps, HouseholdConfigProtocol.IdealistaView),
        (Mail, HouseholdConfigProtocol.IdealistaView),
        (Mail, HouseholdConfigProtocol.AgentView),
        (Mail, HouseholdConfigProtocol.AgentNamesView),
    ];

    // One service for every pair: a refusal changes nothing, so the next caller finds what the first did,
    // and a service a pair was all these cost.
    [Fact]
    public async Task ACallerAskingForAnotherServersView_Is403()
    {
        await using var server = await StartAsync();
        var (household, person) = await server.SeedHouseholdAsync("Casa", "Ana");
        await SetAsync(server, household, HouseholdSections.Keys, _keys);

        foreach (var (credential, view) in _anotherServersViews)
        {
            var response = await PostAsync(server, credential, view,
                new HouseholdConfigQuery(CallToken: CallToken("mcp-idealista", household, person)));

            response.StatusCode.ShouldBe(HttpStatusCode.Forbidden, $"{credential} asking for {view}");
            (await response.Content.ReadAsStringAsync()).ShouldNotContain(IdealistaKey, customMessage: $"{credential} asking for {view}");
        }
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

    // A leaked server credential holding no such token reads nothing of anyone's.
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

    // A schedule fires with no call behind it: the delegation the agent signed for its last write names it.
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

    // Nor is a glucose watch judged for any call: Sugary holds the delegation of the watch's last write.
    [Fact]
    public async Task AWatchsDelegation_ProvesTheHouseholdToSugaryAlone()
    {
        await using var server = await StartAsync();
        var (household, person) = await server.SeedHouseholdAsync("Casa", "Ana");
        await SetAsync(server, household, HouseholdSections.Settings, """{ "name": "Casa", "timeZone": "Asia/Tokyo" }""");
        var account = new Account(household, person);
        var watch = TestDelegations.For(account, "signalr", new DelegatedObject(DelegatedObject.Watch, "low", "{}"));
        var schedule = TestDelegations.For(account, "signalr", new DelegatedObject(DelegatedObject.Schedule, "nightly", "{}"));

        var answered = await AskAsync<HouseholdConfigAnswer<HouseholdSettings>>(server, Sugary, HouseholdConfigProtocol.SettingsView,
            new HouseholdConfigQuery(Delegation: watch));
        var aSchedule = await PostAsync(server, Sugary, HouseholdConfigProtocol.SettingsView, new HouseholdConfigQuery(Delegation: schedule));

        answered.ShouldBe(new HouseholdConfigAnswer<HouseholdSettings>(household, new HouseholdSettings { Name = "Casa", TimeZone = "Asia/Tokyo" }));
        (await RefusalAsync(aSchedule, HttpStatusCode.NotFound)).Reason.ShouldBe(HouseholdConfigRefusal.Unproven);
    }

    // The agent's keys could not be fetched, as just after this service starts before the agent: nothing is known of
    // a proof the agent signed, so the asker is told to come again and not that it holds a bad one. A schedule told
    // the latter was fired on the server's clock instead of its household's.
    [Fact]
    public async Task WhileTheAgentsKeysCannotBeFetched_AProofItSignedIsUnchecked_AndNotRefused()
    {
        await using var server = await StartAsync(agentKeysUrl: DeadEnd.Url());
        var (household, person) = await server.SeedHouseholdAsync("Casa", "Ana");
        var webSearch = await server.MintTunnelCredentialAsync(household, HouseholdServerNames.WebSearch);
        var schedule = TestDelegations.For(
            new Account(household, person), "signalr", new DelegatedObject(DelegatedObject.Schedule, "nightly", "{}"));

        foreach (var (credential, view, query) in new[]
                 {
                     (Agent, HouseholdConfigProtocol.AgentView, new HouseholdConfigQuery(household, AgentToken())),
                     (Agent, HouseholdConfigProtocol.PeopleView, new HouseholdConfigQuery(CallToken: AgentToken())),
                     (Idealista, HouseholdConfigProtocol.IdealistaView, new HouseholdConfigQuery(CallToken: CallToken("mcp-idealista", household, person))),
                     (Scheduling, HouseholdConfigProtocol.SettingsView, new HouseholdConfigQuery(Delegation: schedule)),
                     (webSearch.Credential, HouseholdConfigProtocol.BraveSearchView, new HouseholdConfigQuery(CallToken: WebSearchToken(household, household, person)))
                 })
        {
            var response = await PostAsync(server, credential, view, query);

            (await RefusalAsync(response, HttpStatusCode.ServiceUnavailable)).Reason.ShouldBe(HouseholdConfigRefusal.KeysUnavailable, view);
        }
    }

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
}