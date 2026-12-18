using Domain.DTOs.Tunnel;
using Infrastructure.Tunnels;
using Shouldly;

namespace Tests.Unit.Deployment;

public partial class DeploymentConformanceTests
{
    // A household's server opens its tunnel through the proxy on the main host to the relay in the
    // agent: the one door, and only that path.
    [Fact]
    public void TheTunnel_ReachesTheRelayOnTheMainHostAlone()
    {
        var hosts = DeploymentFiles.Caddyfile().Hosts.Where(h => !h.Name.StartsWith('(')).ToList();

        var route = hosts.Single(h => h.Name == MainHost).Routes.Single(r => r.Matcher == TunnelProtocol.Path);
        route.Upstream.ShouldBe("agent:8080");
        route.ForwardAuth.ShouldBeNull();
        foreach (var host in hosts.Where(h => h.Name != MainHost))
        {
            RouteFor(host, TunnelProtocol.Path)?.Upstream.ShouldNotBe("agent:8080", host.Name);
        }
    }

    [Fact]
    public void NothingUnderTheTunnelsPath_ReachesTheAgent()
    {
        var host = DeploymentFiles.Caddyfile().Host(MainHost);

        RouteFor(host, $"{TunnelProtocol.Path}/anything")?.Upstream.ShouldNotBe("agent:8080");
        RouteFor(host, $"{TunnelProtocol.Path}s")?.Upstream.ShouldNotBe("agent:8080");
    }

    [Fact]
    public void NoOutpostRegistrationRoute_ReachesTheAgent()
    {
        var host = DeploymentFiles.Caddyfile().Host(MainHost);

        RouteFor(host, "/api/outposts")?.Upstream.ShouldNotBe("agent:8080");
        RouteFor(host, "/api/outposts/laptop")?.Upstream.ShouldNotBe("agent:8080");
    }

    [Fact]
    public void TheOutpostsSharedSecret_IsGoneFromTheDeployment()
    {
        DeploymentFiles.Placeholders().Keys.ShouldNotContain("OUTPOSTS__SHAREDSECRET");
        DeploymentFiles.Compose().Services.Values
            .Where(s => s.Environment.Keys.Any(k => k.StartsWith("OUTPOSTS__", StringComparison.OrdinalIgnoreCase))
                        || s.Environment.Values.Any(v => v.Contains("OUTPOSTS__", StringComparison.Ordinal)))
            .Select(s => s.Name)
            .ShouldBeEmpty();
    }

    // The servers behind the proxy believe the identity headers it copies because only the proxy
    // reaches them, so the sandbox, which runs whatever the model writes, is a household's server on a
    // network nobody else is on (TenantKitConformanceTests), reaching the deployment by its tunnel alone.
    [Fact]
    public void NothingInTheDeployment_RunsTheModelsCommands()
    {
        var compose = DeploymentFiles.Compose();

        compose.Services.Values
            .Where(s => s.Image == "mcp-sandbox:latest" || s.Dockerfile == "McpServerSandbox/Dockerfile")
            .Select(s => s.Name)
            .ShouldBeEmpty();
        compose.Networks.Keys.ShouldBe(["jackbot", "apps-browser", "apps-runner"]);
        compose.Service("agent").Networks.ShouldBe(["jackbot"]);
        DeploymentFiles.Placeholders().Keys.ShouldNotContain("MCP_SECRET_SANDBOX");
    }

    // A household's servers are reached through their tunnels: the agent dials none by host, and the
    // accounts service admits none by a deployment secret.
    [Theory]
    [InlineData("mcp-websearch", new[] { "camoufox" })]
    [InlineData("mcp-vault", new string[0])]
    [InlineData("mcp-library", new[] { "qbittorrent", "jackett", "plex", "filebrowser" })]
    [InlineData("mcp-sandbox", new string[0])]
    [InlineData("mcp-printer", new string[0])]
    [InlineData("mcp-homeassistant", new[] { "homeassistant", "music-assistant" })]
    [InlineData("mcp-channel-voice", new[] { "tse-extractor" })]
    public void AHouseholdsOwnServer_IsNoServiceOfTheDeployment(string server, string[] beside)
    {
        var compose = DeploymentFiles.Compose();
        var agent = compose.Service("agent").Environment;

        compose.Services.Keys.ShouldNotContain(server);
        compose.Services.Keys.Intersect(beside).ShouldBeEmpty();
        agent.Keys.ShouldNotContain($"MCP__SECRETS__{server}");
        compose.Service("accounts").Environment.Keys.ShouldNotContain($"CALLERS__{server}");
        compose.Services.Values.SelectMany(s => s.DependsOn).ShouldNotContain(server);
    }

    // What only a household's servers read: their credentials, their third-party keys, the announce
    // secret Home Assistant and voice shared, and the paths of their mounts.
    [Theory]
    [InlineData("MCP_SECRET_LIBRARY")]
    [InlineData("MCP_SECRET_VAULT")]
    [InlineData("MCP_SECRET_WEBSEARCH")]
    [InlineData("MCP_SECRET_HOMEASSISTANT")]
    [InlineData("MCP_SECRET_PRINTER")]
    [InlineData("MCP_SECRET_CHANNEL_VOICE")]
    [InlineData("HOMEASSISTANT__TOKEN")]
    [InlineData("MUSICASSISTANT__TOKEN")]
    [InlineData("JACKETT__APIKEY")]
    [InlineData("QBITTORRENT__PASSWORD")]
    [InlineData("BRAVESEARCH__APIKEY")]
    [InlineData("CAPSOLVER__APIKEY")]
    [InlineData("Announce__Token")]
    [InlineData("VAULT_PATH")]
    [InlineData("SANDBOX_HOME_PATH")]
    [InlineData("DATA_PATH")]
    public void AMovedServersSetting_IsNoLongerTheDeployments(string variable)
    {
        DeploymentFiles.Placeholders().Keys.ShouldNotContain(variable);
        DeploymentFiles.Variables(DeploymentFiles.Directory).ShouldNotContain(variable);
    }

    // The home's media and the host's devices are the household's; the render node is for memory's
    // embeddings on the GPU (Lemonade) and a check's WebGL (apps-browser).
    [Fact]
    public void TheDeployment_MountsNoMedia_AndHandsTheRenderNodeToLemonadeAndTheChecksBrowserAlone()
    {
        var services = DeploymentFiles.Compose().Services.Values;

        services.Where(s => s.Volumes.Any(v => v.Contains("${DATA_PATH", StringComparison.Ordinal)))
            .Select(s => s.Name)
            .ShouldBeEmpty();
        services.Where(s => s.Devices.Count > 0).Select(s => s.Name).ShouldBe(["lemonade-embeddings", "apps-browser"], ignoreOrder: true);
        services.Where(s => s.Devices.Count > 0).ShouldAllBe(s => s.Devices.SequenceEqual(new[] { "/dev/dri:/dev/dri" }));
        DeploymentFiles.Compose("docker-compose.override.no-dri.yml").Services.Keys
            .ShouldBe(["lemonade-embeddings", "apps-browser", "mcp-apps"], ignoreOrder: true);
    }

    // The relay forwards /browse/* down the household's web search tunnel to its pages listener.
    [Fact]
    public void TheBrowsePages_ReachTheRelayOnTheMainHostAlone()
    {
        var hosts = DeploymentFiles.Caddyfile().Hosts.Where(h => !h.Name.StartsWith('(')).ToList();

        var route = hosts.Single(h => h.Name == MainHost).Routes.Single(r => r.Matcher == $"{BrowsePages.Path}/*");
        route.Upstream.ShouldBe("agent:8080");
        route.ForwardAuth.ShouldBeNull();
        foreach (var host in hosts.Where(h => h.Name != MainHost))
        {
            RouteFor(host, $"{BrowsePages.Path}/handoff/x")?.Upstream.ShouldNotBe("agent:8080", host.Name);
        }
    }

    // Every reverse_proxy line, nested ones included: the browse server is reached through its tunnel alone.
    [Fact]
    public void NothingTheProxyRoutes_ReachesTheBrowseServer()
    {
        var upstreams = DeploymentFiles.Caddyfile().Hosts
            .SelectMany(h => h.Body.Split('\n'))
            .Select(l => l.Trim())
            .Where(l => l.StartsWith("reverse_proxy ", StringComparison.Ordinal))
            .SelectMany(l => l["reverse_proxy ".Length..].TrimEnd('{').Split(' ', StringSplitOptions.RemoveEmptyEntries))
            // http://mcp-websearch:8081 names the same server as mcp-websearch:8081.
            .Select(u => u.Contains("://", StringComparison.Ordinal) ? u[(u.IndexOf("://", StringComparison.Ordinal) + 3)..] : u)
            .ToList();

        upstreams.ShouldNotBeEmpty();
        upstreams.ShouldNotContain(u => u.Split(':')[0] == BrowseServerListeners.Service);
    }

    [Fact]
    public void TheRelaysEndpointForSharedServers_IsNeverRoutedThroughTheProxy()
    {
        var hosts = DeploymentFiles.Caddyfile().Hosts.Where(h => !h.Name.StartsWith('(')).ToList();

        hosts.ShouldContain(h => h.Routes.Any(r => r.Upstream == "agent:8080"), "a host routes the agent's API");
        foreach (var host in hosts)
        {
            RouteFor(host, $"{RelayedCallProtocol.For(HouseholdServerNames.Voice)}/api/voice/announce")?.Upstream
                .ShouldNotBe("agent:8080", host.Name);
        }
    }

    // A timer and a glucose alarm ring the household's voice server through the relay, presenting the
    // credential and name the agent dials the caller by; the voice server never asks for the announce secret.
    [Theory]
    [InlineData("mcp-timers")]
    [InlineData("mcp-sugary")]
    public void ARelayedCaller_ReachesTheHouseholdsVoiceThroughTheRelayAlone(string caller)
    {
        var compose = DeploymentFiles.Compose();
        var server = compose.Service(caller);

        server.Environment.GetValueOrDefault("VOICEHUB__BASEURL")
            .ShouldBe($"http://agent:8080{RelayedCallProtocol.For(HouseholdServerNames.Voice)}/");
        server.Environment.GetValueOrDefault("MCP__AUDIENCE").ShouldBe(caller);
        compose.Service("agent").Environment.GetValueOrDefault($"MCP__SECRETS__{caller}")
            .ShouldBe(server.Environment["MCP__SHAREDSECRET"]);
        server.Environment.Keys.ShouldNotContain(key => key.StartsWith("Announce__", StringComparison.OrdinalIgnoreCase));
        server.Environment.Values.ShouldNotContain(value => value.Contains("mcp-channel-voice", StringComparison.Ordinal));
        server.DependsOn.ShouldNotContain("mcp-channel-voice");
    }
}