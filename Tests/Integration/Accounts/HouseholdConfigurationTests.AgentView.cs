using System.Net;
using Accounts.Tunnels;
using Domain.DTOs.Household;
using Domain.Outposts;
using Domain.Security.Signing;
using Shouldly;
using StackExchange.Redis;

namespace Tests.Integration.Accounts;

public partial class HouseholdConfigurationTests
{
    // For a turn, the household of the identity it verified; for dreaming and memory extraction, the one
    // the work carries.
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

    // Each once; a revoked one's name is gone, and a machine's credential never names one.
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

    [Fact]
    public async Task TheHomeHousehold_IsSaidToBeTheHome()
    {
        await using var server = await StartAsync();
        var fran = await server.MintOperatorAsync("Fran");

        (await AgentViewAsync(server, fran.TenantId)).IsHome.ShouldBeTrue();
    }

    // The agent's catalogue for its channels, and a turn that acts for nobody, are the home's, asked for
    // before any turn could tell it the home's id.
    [Fact]
    public async Task TheAgent_AskingForTheHome_IsAnsweredTheHomesView()
    {
        await using var server = await StartAsync();
        var home = (await server.MintOperatorAsync("Fran")).TenantId;

        var config = await AgentViewAsync(server, HouseholdConfigProtocol.HomeHousehold);

        config.HouseholdId.ShouldBe(home);
        config.IsHome.ShouldBeTrue();
    }

    // Dreaming has no call behind it: the agent walks every household and its people, the one that has
    // nobody yet too.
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
}