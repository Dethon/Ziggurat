using System.Globalization;
using Accounts.Internal;
using Accounts.Settings;
using Agent.App;
using Domain.DTOs.Tunnel;
using Domain.Security;
using McpServerSugary.Channel;
using Shouldly;

namespace Tests.Unit.Deployment;

public partial class DeploymentConformanceTests
{
    // Caddy's handle passes the path as it is, which is the path the service maps its routes under.
    // SexyTime's and Sugary's hosts route it too, so their apps ask /accounts/me and sign in same-origin.
    [Theory]
    [InlineData(MainHost)]
    [InlineData(SexyHost)]
    [InlineData(SugaryHost)]
    public void TheAccountsPages_ReachTheAccountsService(string hostName)
    {
        var host = DeploymentFiles.Caddyfile().Host(hostName);

        host.Routes.ShouldContain(r => r.Matcher == "/accounts/*" && r.Upstream == "accounts:8080");
    }

    // Asked server to server, never by a browser: the refusal comes before the accounts route.
    [Fact]
    public void TheAccountsInternalApi_IsAnswered404OnEveryHostThatReachesTheService()
    {
        var hosts = DeploymentFiles.Caddyfile().Hosts
            .Where(h => h.Routes.Any(r => r.Upstream == "accounts:8080"))
            .ToList();

        hosts.ShouldNotBeEmpty();
        hosts.ShouldAllBe(h => h.Routes.Any(r => r.Matcher == "/accounts/internal/*"), "a host routes the internal API");
        foreach (var host in hosts)
        {
            var routes = host.Routes.ToList();
            var refusal = routes.FindIndex(r => r.Matcher == "/accounts/internal/*");
            routes[refusal].Upstream.ShouldBeNull();
            routes[refusal].Body.ShouldContain("respond 404");
            refusal.ShouldBeLessThan(routes.FindIndex(r => r.Upstream == "accounts:8080"), host.Name);
        }
    }

    // The keys assertions verify with are asked for without a credential, so the proxy alone keeps them inside.
    [Fact]
    public void TheAccountsJwks_IsRefusedThroughTheProxyOnEveryHost() =>
        ShouldBeRefusedThroughTheProxyOnEveryHost(InternalApi.JwksPath);

    // From outside, the check would be an oracle for whether a guessed or stolen credential still works.
    [Fact]
    public void TheTunnelCredentialCheck_IsRefusedThroughTheProxyOnEveryHost() =>
        ShouldBeRefusedThroughTheProxyOnEveryHost(TunnelCredentialProtocol.VerifyPath);

    private static void ShouldBeRefusedThroughTheProxyOnEveryHost(string path)
    {
        var hosts = DeploymentFiles.Caddyfile().Hosts.Where(h => !h.Name.StartsWith('(')).ToList();

        hosts.ShouldNotBeEmpty();
        foreach (var host in hosts)
        {
            var route = RouteFor(host, path);
            route.ShouldNotBeNull(host.Name);
            route.Upstream.ShouldNotBe("accounts:8080", host.Name);
            if (host.Routes.Any(r => r.Upstream == "accounts:8080"))
            {
                route.Matcher.ShouldBe("/accounts/internal/*", host.Name);
                route.Body.ShouldContain("respond 404", customMessage: host.Name);
            }
        }
    }

    // On the compose network, where the proxy's 404 above does not reach; the apps' default is the same address.
    [Theory]
    [InlineData("mcp-channel-signalr")]
    [InlineData("mcp-sugary")]
    [InlineData("observability")]
    [InlineData("agent")]
    [InlineData("mcp-apps")]
    public void TheAppsThatBelieveTheAssertion_FetchTheAccountsServicesKeys(string service)
    {
        var expected = $"http://accounts:8080{InternalApi.JwksPath}";

        DeploymentFiles.Compose().Service(service).Environment.GetValueOrDefault("ACCOUNTS__JWKSURL")
            .ShouldBe(expected, service);
        AssertionVerifier.DefaultJwksUrl.ShouldBe(expected);
    }

    // A household's voice server is no such caller: it asks on its tunnel's accounts back-call
    // (channel-identity.md).
    [Theory]
    [InlineData("mcp-channel-signalr")]
    [InlineData("mcp-channel-telegram")]
    [InlineData("mcp-idealista")]
    [InlineData("mcp-scheduling")]
    [InlineData("mcp-sugary")]
    [InlineData("mcp-apps")]
    [InlineData("mcp-mail")]
    public void TheAccountsServicesCallers_PresentTheirOwnMcpCredential(string caller)
    {
        var compose = DeploymentFiles.Compose();

        compose.Service("accounts").Environment.GetValueOrDefault($"CALLERS__{caller}")
            .ShouldBe(compose.Service(caller).Environment["MCP__SHAREDSECRET"]);
    }

    [Fact]
    public void TheAccountsService_AdmitsNoCallerThatIsNotADeploymentServer()
    {
        var compose = DeploymentFiles.Compose();

        compose.Service("accounts").Environment.Keys
            .Where(k => k.StartsWith("CALLERS__", StringComparison.Ordinal))
            .Select(k => k["CALLERS__".Length..])
            .ShouldAllBe(caller => compose.Services.ContainsKey(caller));
    }

    // The service confines each caller to its own channel by the name compose gives it, so a caller
    // renamed on one side alone would be refused everything it asks.
    [Fact]
    public void EveryChannelCallerOfTheAccountsService_IsOneItKnowsTheChannelOf()
    {
        var compose = DeploymentFiles.Compose();

        compose.Service("accounts").Environment.Keys
            .Where(k => k.StartsWith("CALLERS__", StringComparison.Ordinal))
            .Select(k => k["CALLERS__".Length..])
            .Where(caller => caller != HouseholdImportApi.Caller)
            .ShouldBe(
                [
                    InternalCallers.SignalR, InternalCallers.Telegram, InternalCallers.Agent,
                    InternalCallers.Idealista, InternalCallers.Scheduling, InternalCallers.Sugary, InternalCallers.Timers,
                    InternalCallers.Apps, InternalCallers.Mail
                ],
                ignoreOrder: true);
    }

    // The agent has no /mcp, so its relay asks with the agent API's credential.
    [Fact]
    public void TheRelay_AsksTheAccountsServiceWithTheAgentApisCredential()
    {
        var compose = DeploymentFiles.Compose();

        compose.Service("accounts").Environment.GetValueOrDefault($"CALLERS__{InternalCallers.Agent}")
            .ShouldBe(compose.Service("agent").Environment["AGENTAPI__SHAREDSECRET"]);
    }

    // A revoked tunnel credential is announced for the relay to close its tunnel.
    [Fact]
    public void TheAccountsService_AnnouncesRevocationsOnTheAgentsRedis()
    {
        var compose = DeploymentFiles.Compose();
        var accounts = compose.Service("accounts");

        accounts.Environment.GetValueOrDefault("REDIS__CONNECTIONSTRING")
            .ShouldBe(compose.Service("agent").Environment["REDIS__CONNECTIONSTRING"]);
        accounts.DependsOn.ShouldContain("redis");
    }

    [Fact]
    public void TheAccountsService_KeepsItsStoreInAVolumeOfItsOwnThatItsUserOwns()
    {
        var compose = DeploymentFiles.Compose();
        var accounts = compose.Service("accounts");

        accounts.Volumes.ShouldBe(["./volumes/accounts:/data"]);
        accounts.User.ShouldBe("${PUID:-1654}:${PGID:-1654}");
        compose.Services.Values.Where(s => s.Name != "accounts" && s.Name != "accounts-volume")
            .ShouldNotContain(s => s.Volumes.Any(v => v.StartsWith("./volumes/accounts:", StringComparison.Ordinal)));
        // Docker creates a missing bind-mount folder as root; the one-shot step hands it to the service's user.
        var volume = compose.Service("accounts-volume");
        volume.Volumes.ShouldBe(["./volumes/accounts:/data"]);
        accounts.DependsOn.ShouldContain("accounts-volume");
    }

    // A passkey is bound to the relying party, the cookie to its domain and a sign-in's return to the
    // allowed origins, so all three must describe the hosts the proxy serves.
    [Fact]
    public void TheAccountsService_IsToldTheDeploymentsOwnHosts()
    {
        var caddy = DeploymentFiles.Caddyfile();
        var environment = DeploymentFiles.Compose().Service("accounts").Environment;
        var relyingParty = environment["WEBAUTHN__RELYINGPARTYID"];
        var origins = environment.Where(e => e.Key.StartsWith("ALLOWEDORIGINS__", StringComparison.Ordinal))
            .Select(e => new Uri(e.Value))
            .ToList();
        var publicBase = new Uri(environment["PUBLICBASEURL"]);

        origins.ShouldNotBeEmpty();
        origins.ShouldAllBe(o => o.Scheme == "https" && caddy.Hosts.Any(h => h.Name == o.Host));
        origins.ShouldAllBe(o => o.Host.EndsWith("." + relyingParty, StringComparison.Ordinal));
        environment["SESSIONCOOKIE__DOMAIN"].ShouldBe("." + relyingParty);
        publicBase.Host.ShouldBe(MainHost);
        origins.ShouldContain(o => o.Host == publicBase.Host, "sign-in is served there, so its passkey ceremonies run there");
    }

    [Fact]
    public void TheHouseholdMigration_RunsOnlyWhenAskedFor()
    {
        var migration = DeploymentFiles.Compose().Service("household-migration");

        migration.Profiles.ShouldBe(["migrate"]);
        migration.Ports.ShouldBeEmpty();
        migration.DependsOn.ShouldBe(["base-sdk", "redis", "accounts"], ignoreOrder: true);
    }

    // The accounts service spells Sugary's channel again, as it references no server.
    [Fact]
    public void TheSugaryChannelTheAccountsServiceHoldsAssertionsTo_IsSugarysOwn() =>
        InternalCallers.SugaryChannel.ShouldBe(SugaryChannel.ChannelId);

    [Fact]
    public void TheHouseholdConfigMasterKey_IsAnEmptyPlaceholderTheAccountsServiceReads()
    {
        DeploymentFiles.Placeholders()["HOUSEHOLD_CONFIG_MASTER_KEY"].ShouldBeEmpty();
        DeploymentFiles.Compose().Service("accounts").Environment.GetValueOrDefault("HOUSEHOLDCONFIG__MASTERKEY")
            .ShouldBe("${HOUSEHOLD_CONFIG_MASTER_KEY}");
    }

    // A shared server proves which household it asks about with the call token it was handed, and the
    // agent proves itself with one of its own.
    [Fact]
    public void TheAccountsService_ChecksCallTokensAgainstTheAgentsKeys()
    {
        var expected = $"http://agent:8080{AgentKeysApi.Path}";

        DeploymentFiles.Compose().Service("accounts").Environment.GetValueOrDefault("AGENTKEYSURL").ShouldBe(expected);
        AccountsSettings.DefaultAgentKeysUrl.ShouldBe(expected);
    }

    // The operator's household list shows each household's connected servers, which only the relay
    // knows; the agent API's secret is the one credential the agent already presents to accounts.
    [Fact]
    public void TheAccountsService_AsksTheAgentsRelayWithTheAgentApisSecret()
    {
        var compose = DeploymentFiles.Compose();
        var accounts = compose.Service("accounts").Environment;

        accounts.GetValueOrDefault("AGENTURL").ShouldBe(AccountsSettings.DefaultAgentUrl);
        AccountsSettings.DefaultAgentUrl.ShouldBe("http://agent:8080");
        accounts.GetValueOrDefault("CALLERS__agent").ShouldBe(compose.Service("agent").Environment["AGENTAPI__SHAREDSECRET"]);
    }

    [Fact]
    public void TheHouseholdImport_IsAdmittedByACredentialOnlyTheMigrationHolds()
    {
        var compose = DeploymentFiles.Compose();
        const string credential = "${HOUSEHOLD_MIGRATION_SECRET}";

        compose.Service("accounts").Environment["CALLERS__household-migration"].ShouldBe(credential);
        compose.Service("household-migration").Environment["ACCOUNTS__CREDENTIAL"].ShouldBe(credential);
        DeploymentFiles.Placeholders()["HOUSEHOLD_MIGRATION_SECRET"].ShouldBeEmpty();
    }

    // It runs before the home moves into the tenant kit, whose voice reads the same folder once the
    // move carries it over (TenantKit/README.md).
    [Fact]
    public void TheHouseholdMigration_MountsTheVolumesItMovesDataInWhereItLooksForThem()
    {
        var compose = DeploymentFiles.Compose();
        var migration = compose.Service("household-migration");
        var defaults = new global::HouseholdMigration.MigrationSettings();
        string source(ComposeService service, string target) =>
            service.Volumes.Single(v => v.EndsWith($":{target}", StringComparison.Ordinal)).Split(':')[0];

        source(migration, "/sugary").ShouldBe(source(compose.Service("mcp-sugary"), "/data"));
        source(migration, "/voices").ShouldBe(source(DeploymentFiles.KitCompose().Service("mcp-channel-voice"), "/voices"));
        migration.Volumes.ShouldContain("./volumes/household-migration:/input:ro");
        Path.GetDirectoryName(defaults.SugaryDatabasePath).ShouldBe("/sugary");
        Path.GetFileName(defaults.SugaryDatabasePath)
            .ShouldBe(Path.GetFileName(new global::McpServerSugary.Settings.SugarySettings().DatabasePath));
        defaults.VoicesPath.ShouldBe("/voices");
        migration.User.ShouldBe(compose.Service("mcp-sugary").User);
        migration.User.ShouldBe(DeploymentFiles.KitCompose().Service("mcp-channel-voice").User);
    }

    // A turn carries the kept answer's assertion, which must have most of its life left for the hop to the agent.
    [Fact]
    public void TheTelegramBotsKeptAnswer_LeavesItsAssertionHalfItsLifetime()
    {
        var linked = TimeSpan.Parse(
            ShippedSetting("McpChannelTelegram", "LinkCache", "Linked").GetString()!, CultureInfo.InvariantCulture);
        var lifetime = TimeSpan.Parse(
            ShippedSetting("Accounts", "AssertionLifetime").GetString()!, CultureInfo.InvariantCulture);

        linked.ShouldBeLessThanOrEqualTo(lifetime / 2);
    }
}