using System.Globalization;
using System.Text.RegularExpressions;
using Accounts.Settings;
using Domain.Security;
using Shouldly;

namespace Tests.Unit.Deployment;

public partial class DeploymentConformanceTests
{
    // The images an ask sends wait in the same volume, so they are kept, owned and backed up as the apps are.
    [Fact]
    public void TheAppsServer_KeepsItsRepositoriesInAVolumeOfItsOwnThatItsUserOwns()
    {
        var compose = DeploymentFiles.Compose();
        var apps = compose.Service("mcp-apps");
        var storage = new global::McpServerApps.Settings.AppsSettings { AppsDomain = "" }.StoragePath;
        var volume = $"./volumes/apps:{storage}";
        global::McpServerApps.Asks.AskUploads.On(storage).StoragePath.ShouldBe($"{storage}/.uploads");

        apps.Volumes.ShouldBe([volume]);
        apps.User.ShouldBe("${PUID:-1654}:${PGID:-1654}");
        apps.Environment.GetValueOrDefault("APPSDOMAIN").ShouldNotBeNullOrWhiteSpace();
        compose.Service("mcp-apps-volume").Volumes.ShouldBe([volume]);
        compose.Service("mcp-apps-volume").Dockerfile.ShouldBe("McpServerApps/Dockerfile");
        apps.DependsOn.ShouldContain("mcp-apps-volume");
        compose.Services.Values.Where(s => s.Name is not ("mcp-apps" or "mcp-apps-volume"))
            .ShouldNotContain(s => s.Volumes.Any(v => v.StartsWith("./volumes/apps:", StringComparison.Ordinal)));
        DeploymentFiles.Placeholders().Keys.ShouldContain("MCP_SECRET_APPS");
    }

    // The pages listener decides who opens what by its own app session.
    [Fact]
    public void TheAppsDomain_IsOneWildcardSite_SendingEverythingToTheAppsServersPagesListener()
    {
        var hosts = DeploymentFiles.Caddyfile().Hosts.Where(h => !h.Name.StartsWith('(')).ToList();
        var listener = new global::McpServerApps.Settings.AppListeners().Pages;
        var pages = $"mcp-apps:{listener}";

        var apps = hosts.Single(h => h.Name.Contains("{$APPSDOMAIN}", StringComparison.Ordinal));
        apps.Name.ShouldBe("*.{$APPSDOMAIN}");
        apps.Body.ShouldContain("import tls_{$CADDY_TLS:cloudflare}");
        apps.ForwardAuth.ShouldBeNull();
        apps.Body.ShouldNotContain("forward_auth");
        apps.Routes.ShouldHaveSingleItem().Matcher.ShouldBeNull();
        apps.Routes[0].Upstream.ShouldBe(pages);
        hosts.Where(h => h != apps).SelectMany(h => h.Routes)
            .ShouldNotContain(r => r.Upstream != null && r.Upstream.StartsWith("mcp-apps", StringComparison.Ordinal));
    }

    // Set once per deployment and no secret. The session cookie is sent to every host under the
    // deployment's domain, and app code must never be sent it.
    [Fact]
    public void TheAppsDomain_IsOneValueTheProxyTheAppsServerAndTheAccountsServiceShare_OutsideTheSessionCookiesDomain()
    {
        var compose = DeploymentFiles.Compose();
        var domain = compose.Service("mcp-apps").Environment["APPSDOMAIN"];
        var cookieDomain = compose.Service("accounts").Environment["SESSIONCOOKIE__DOMAIN"];

        domain.ShouldNotBeNullOrWhiteSpace();
        compose.Service("caddy").Environment.GetValueOrDefault("APPSDOMAIN").ShouldBe(domain);
        compose.Service("accounts").Environment.GetValueOrDefault("APPSDOMAIN").ShouldBe(domain,
            "the app sign-in returns a code only to an origin under it");
        DeploymentFiles.Placeholders().Keys.ShouldNotContain("APPSDOMAIN");
        ("." + domain).EndsWith(cookieDomain, StringComparison.OrdinalIgnoreCase).ShouldBeFalse();
        DeploymentFiles.Caddyfile().Hosts.Where(h => !h.Name.StartsWith('(') && !h.Name.StartsWith('*'))
            .ShouldNotContain(h => h.Name.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));
    }

    // .localhost resolves to loopback and is a secure context in Chromium even on plain http (the
    // `__Host-` cookie and the service worker need one).
    [Fact]
    public void TheSmokeStack_ServesAppsUnderALocalWildcardName()
    {
        var smoke = DeploymentFiles.Compose("docker-compose.override.smoke.yml");
        var domain = smoke.Service("mcp-apps").Environment["APPSDOMAIN"];

        domain.ShouldEndWith(".localhost");
        smoke.Service("caddy").Environment.GetValueOrDefault("APPSDOMAIN").ShouldBe(domain);
        smoke.Service("accounts").Environment.GetValueOrDefault("APPSDOMAIN").ShouldBe(domain);
    }

    [Fact]
    public void TheAppSignIn_IsReachedOnTheMainHost_PastNoSessionCheck()
    {
        var compose = DeploymentFiles.Compose();
        var publicBase = compose.Service("accounts").Environment["PUBLICBASEURL"];
        var host = DeploymentFiles.Caddyfile().Host(MainHost);

        compose.Service("mcp-apps").Environment.GetValueOrDefault("PUBLICBASEURL").ShouldBe(publicBase);
        var route = RouteFor(host, global::Domain.Apps.AppSignIn.Path).ShouldNotBeNull();
        route.Upstream.ShouldBe("accounts:8080");
        route.ForwardAuth.ShouldBeNull();
        host.ForwardAuth.ShouldBeNull();
    }

    [Fact]
    public void TheAppsServer_HearsSessionsEnd_OnTheAccountsServicesRedis()
    {
        var compose = DeploymentFiles.Compose();
        var apps = compose.Service("mcp-apps");

        apps.Environment.GetValueOrDefault("REDISCONNECTIONSTRING")
            .ShouldBe(compose.Service("accounts").Environment["REDIS__CONNECTIONSTRING"]);
        apps.DependsOn.ShouldContain("redis");
    }

    // An app session hands its assertion to the agent with each read, which refuses one that has run out.
    [Fact]
    public void TheAppsServersKeptAssertion_LeavesItHalfItsLifetime()
    {
        var kept = TimeSpan.Parse(
            ShippedSetting("McpServerApps", "Sessions", "AssertionKept").GetString()!, CultureInfo.InvariantCulture);
        var lifetime = TimeSpan.Parse(
            ShippedSetting("Accounts", "AssertionLifetime").GetString()!, CultureInfo.InvariantCulture);

        kept.ShouldBeLessThanOrEqualTo(lifetime / 2);
        new global::McpServerApps.Settings.AppSessionSettings().AssertionKept.ShouldBe(kept);
    }

    // The call's token arrives with at least the refresh margin left, so a check stopped within it never
    // reads on a token that has run out.
    [Fact]
    public void TheAppsServersCheckDeadline_EndsBeforeTheCallsTokenDoes()
    {
        var deadline = TimeSpan.Parse(
            ShippedSetting("McpServerApps", "Checks", "Deadline").GetString()!, CultureInfo.InvariantCulture);
        var margin = TimeSpan.Parse(
            ShippedSetting("Agent", "callTokens", "refreshMargin").GetString()!, CultureInfo.InvariantCulture);

        deadline.ShouldBeLessThanOrEqualTo(margin);
        new global::McpServerApps.Settings.AppCheckSettings().Deadline.ShouldBe(deadline);
    }

    // An app's ./check piped in a sandbox command is an action the sandbox's bridge waits on.
    [Fact]
    public void ABridgedAction_OutlastsTheLongestAction()
    {
        var http = File.ReadAllText(Path.Combine(Tests.E2E.Fixtures.TestHelpers.FindSolutionRoot(), "sandbox-runtime", "src", "vfs", "http.rs"));
        var within = TimeSpan.FromSeconds(int.Parse(
            Regex.Match(http, @"ACTION_WITHIN: Duration = Duration::from_secs\((\d+)\)").Groups[1].Value, CultureInfo.InvariantCulture));
        var deadline = TimeSpan.Parse(
            ShippedSetting("McpServerApps", "Checks", "Deadline").GetString()!, CultureInfo.InvariantCulture);
        var longest = TimeSpan.FromSeconds(ShippedSetting("McpServerSandbox", "MaxTimeoutSeconds").GetInt32());

        within.ShouldBeGreaterThan(deadline);
        within.ShouldBeGreaterThanOrEqualTo(longest);
    }

    // Both are on networks the dashboard is kept off, so their health is the apps server's to report, asked where
    // it dials them for what they do.
    [Theory]
    [InlineData("apps-browser", "CHECKS__BROWSER__ENDPOINT")]
    [InlineData("apps-runner", "BACKGROUND__RUNNER")]
    public void TheAppsServer_ReportsTheContainersOnlyItReaches(string helper, string dialled)
    {
        var compose = DeploymentFiles.Compose();
        var apps = compose.Service("mcp-apps").Environment;

        var probed = apps.GetValueOrDefault($"METRICS__HELPERS__{helper}").ShouldNotBeNull();
        new Uri(probed).Authority.ShouldBe(new Uri(apps[dialled]).Authority);
        compose.Service(helper).Networks.Intersect(compose.Service("observability").Networks).ShouldBeEmpty();
    }

    [Fact]
    public void TheAppsServer_PushesWithTheDeploymentsOwnKeys()
    {
        var compose = DeploymentFiles.Compose();
        string[] keys = ["WEBPUSH__SUBJECT", "WEBPUSH__PUBLICKEY", "WEBPUSH__PRIVATEKEY"];

        foreach (var key in keys)
        {
            compose.Service("mcp-apps").Environment.GetValueOrDefault(key).ShouldBe($"${{{key}}}");
            compose.Service("mcp-sugary").Environment.GetValueOrDefault(key).ShouldBe($"${{{key}}}");
            DeploymentFiles.Placeholders().Keys.ShouldContain(key);
        }
    }

    // Believed on the apps server's own credential, so holding the agent API's opens nothing here.
    [Fact]
    public void TheAppsServer_ReadsThroughTheAgent_WithTheCredentialTheAgentHoldsForIt()
    {
        var compose = DeploymentFiles.Compose();
        var apps = compose.Service("mcp-apps").Environment;
        var dialled = ServerAddress.FromUrl(ShippedSetting("Agent", "sharedServers", "apps").GetString()!).ShouldNotBeNull();

        dialled.Name.ShouldBe("mcp-apps");
        apps.GetValueOrDefault("AGENTURL").ShouldBe("http://agent:8080");
        apps["MCP__SHAREDSECRET"].ShouldBe(compose.Service("agent").Environment[$"MCP__SECRETS__{dialled.Name}"]);
        foreach (var host in DeploymentFiles.Caddyfile().Hosts.Where(h => !h.Name.StartsWith('(')))
        {
            RouteFor(host, global::Domain.Apps.AppCalls.AgentRoute("read"))?.Upstream.ShouldNotBe("agent:8080", host.Name);
        }
    }

    // For the spaces page, with an assertion the accounts service signs itself.
    [Fact]
    public void TheAccountsService_AsksTheAppsServersListingOnItsMcpListener()
    {
        var compose = DeploymentFiles.Compose();
        var accounts = compose.Service("accounts");

        accounts.Environment.GetValueOrDefault("APPSURL").ShouldBe(AccountsSettings.DefaultAppsUrl);
        var mcpListener = new global::McpServerApps.Settings.AppListeners().Mcp;
        AccountsSettings.DefaultAppsUrl.ShouldBe($"http://mcp-apps:{mcpListener}");
        compose.Service("mcp-apps").Networks.ShouldContain(accounts.Networks.ShouldHaveSingleItem());
        foreach (var host in DeploymentFiles.Caddyfile().Hosts.Where(h => !h.Name.StartsWith('(')))
        {
            RouteFor(host, global::Domain.Apps.PublishedApps.Path)?.Upstream.ShouldNotBe("mcp-apps:8080", host.Name);
        }
    }

    // For WebChat's space switcher, with the accounts service's word for the connection's session on
    // persons-apps, which only the hub may ask for.
    [Fact]
    public void TheChatHub_AsksTheAppsServersListingOfAPersonsAppsOnItsMcpListener()
    {
        var compose = DeploymentFiles.Compose();
        var hub = compose.Service("mcp-channel-signalr");
        var mcpListener = new global::McpServerApps.Settings.AppListeners().Mcp;

        hub.Environment.GetValueOrDefault("APPSURL").ShouldBe($"http://mcp-apps:{mcpListener}");
        compose.Service("mcp-apps").Networks.ShouldContain(hub.Networks.ShouldHaveSingleItem());
        foreach (var host in DeploymentFiles.Caddyfile().Hosts.Where(h => !h.Name.StartsWith('(')))
        {
            RouteFor(host, global::Domain.Apps.PersonsApps.Path)?.Upstream.ShouldNotBe("mcp-apps:8080", host.Name);
        }
    }
}