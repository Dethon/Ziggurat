using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Tests.E2E.Fixtures;

namespace Tests.Integration.Fixtures;

// Brings up the five MCP servers jonas connects to (mcp-vault, mcp-sandbox, mcp-websearch,
// mcp-idealista, mcp-homeassistant) and the SignalR channel server as real Docker containers,
// so the benchmark times the actual MCP handshake + tool/resource discovery surface area.
// mcp-homeassistant is backed by a real Home Assistant container (see HomeAssistantSeed) on the
// same network, so the home_assistant_guide prompt's live catalog fetch exercises the real path
// instead of a stub — the benchmark measures genuine session-build overhead.
public class JonasMcpStackFixture : IAsyncLifetime
{
    private static readonly TimeSpan _startupTimeout = TimeSpan.FromMinutes(15);

    private INetwork? _network;
    private IContainer? _redis;
    private IContainer? _homeAssistant;
    private HostMountDirectory? _haMount;
    private string? _haConfigDir;
    private IContainer? _mcpVault;
    private IContainer? _mcpSandbox;
    private IContainer? _mcpWebsearch;
    private IContainer? _mcpIdealista;
    private IContainer? _mcpHomeassistant;
    private IContainer? _mcpChannelSignalR;

    public IReadOnlyList<string> Endpoints { get; private set; } = [];

    // SignalR channel endpoints — the agent connects to /mcp as an MCP client, while a
    // browser-style client connects to /hubs/chat.
    public string SignalRChannelMcpEndpoint { get; private set; } = null!;
    public string SignalRHubUrl { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        using var cts = new CancellationTokenSource(_startupTimeout);
        var ct = cts.Token;

        var solutionRoot = TestHelpers.FindSolutionRoot();

        // Each built only when its source, or its base's, is not what it was last built from (CheckoutImages).
        // Distinct images build side by side.
        await Task.WhenAll(new[]
        {
            E2EImages.McpVault, E2EImages.McpSandbox, E2EImages.McpWebSearch, E2EImages.McpIdealista,
            E2EImages.McpHomeAssistant, E2EImages.ChannelSignalR
        }.Select(image => CheckoutImages.EnsureAsync(solutionRoot, image, ct)));

        _network = TestContainers.Network()
            .WithName($"benchmark-{Guid.NewGuid():N}")
            .Build();
        await _network.CreateAsync(ct);

        // The channel server expects Redis at "redis:6379" on this network for state.
        _redis = TestContainers.Container("redis/redis-stack-server:latest")
            .WithName($"redis-bench-{Guid.NewGuid():N}")
            .WithNetwork(_network)
            .WithNetworkAliases("redis")
            .WithPortBinding(6379, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilExternalTcpPortIsAvailable(6379))
            .Build();
        await _redis.StartPatientlyAsync(ct);

        // Boot a real Home Assistant on the benchmark network under the alias the agent's HA client
        // expects by default (http://homeassistant:8123). Started before the MCP servers so its
        // ~30-60s cold start overlaps their startup; the API-ready wait runs once everything is up.
        _haMount = HostMountDirectory.Claim("ha-bench");
        _haConfigDir = _haMount.Path;
        var haToken = HomeAssistantSeed.WriteConfig(_haConfigDir);
        _homeAssistant = TestContainers.Container(HomeAssistantSeed.ContainerImage)
            .WithName($"homeassistant-bench-{Guid.NewGuid():N}")
            .WithNetwork(_network)
            .WithNetworkAliases("homeassistant")
            .WithBindMount(_haConfigDir, "/config")
            .WithEnvironment("TZ", "UTC")
            .WithPortBinding(HomeAssistantSeed.Port, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilExternalTcpPortIsAvailable(HomeAssistantSeed.Port))
            .Build();
        await _homeAssistant.StartPatientlyAsync(ct);

        _mcpVault = await StartContainer(E2EImages.McpVault.ImageName, "mcp-vault", ct);
        _mcpSandbox = await StartContainer(E2EImages.McpSandbox.ImageName, "mcp-sandbox", ct, compose: b => b.AsCompose());
        _mcpWebsearch = await StartContainer(E2EImages.McpWebSearch.ImageName, "mcp-websearch", ct);
        _mcpIdealista = await StartContainer(E2EImages.McpIdealista.ImageName, "mcp-idealista", ct);
        // mcp-homeassistant reaches the real HA above via the default BaseUrl (network alias
        // `homeassistant`); it only needs the matching long-lived token.
        _mcpHomeassistant = await StartContainer(
            E2EImages.McpHomeAssistant.ImageName, "mcp-homeassistant", ct,
            new Dictionary<string, string> { ["HOMEASSISTANT__TOKEN"] = haToken });

        _mcpChannelSignalR = TestContainers.Container(E2EImages.ChannelSignalR.ImageName)
            .WithName($"mcp-channel-signalr-bench-{Guid.NewGuid():N}")
            .WithNetwork(_network)
            .WithNetworkAliases("mcp-channel-signalr")
            .WithPortBinding(8080, true)
            .WithEnvironment("REDISCONNECTIONSTRING", "redis:6379")
            .WithEnvironment("MCP__SHAREDSECRET", McpTestSecret.Value)
            .WithCallTokensFromTheTestProcess()
            .WithEnvironment("AGENTS__0__ID", "jonas")
            .WithEnvironment("AGENTS__0__NAME", "Jonas")
            .WithEnvironment("AGENTS__0__DESCRIPTION", "General assistant")
            // POST against the SignalR negotiate endpoint succeeds (200) only after Kestrel
            // has fully started and the DI graph (including Redis connect) is built. TCP-only
            // checks return before the channel can actually serve MCP requests, which leaves
            // the agent's McpClient.CreateAsync racing the app startup.
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilHttpRequestIsSucceeded(r => r
                    .ForPort(8080)
                    .ForPath("/hubs/chat/negotiate")
                    .WithMethod(HttpMethod.Post)))
            .Build();
        await _mcpChannelSignalR.StartPatientlyAsync(ct);

        // All containers are up; ensure HA's REST API is fully ready (states/services/template) before
        // tests run, so the first session build hits a live HA rather than one still booting.
        var haBaseUrl = $"http://{_homeAssistant.Hostname}:{_homeAssistant.GetMappedPublicPort(HomeAssistantSeed.Port)}";
        await HomeAssistantSeed.WaitForApiReadyAsync(_homeAssistant, haBaseUrl, haToken);

        Endpoints =
        [
            EndpointFor(_mcpVault),
            EndpointFor(_mcpSandbox),
            EndpointFor(_mcpWebsearch),
            EndpointFor(_mcpIdealista),
            EndpointFor(_mcpHomeassistant),
        ];

        SignalRChannelMcpEndpoint = $"http://{_mcpChannelSignalR.Hostname}:{_mcpChannelSignalR.GetMappedPublicPort(8080)}/mcp";
        await Task.WhenAll(Endpoints.Append(SignalRChannelMcpEndpoint).Select(at => McpTestSecret.HasTheKeysAsync(at, ct)));
        SignalRHubUrl = $"http://{_mcpChannelSignalR.Hostname}:{_mcpChannelSignalR.GetMappedPublicPort(8080)}/hubs/chat";
    }

    private async Task<IContainer> StartContainer(
        string image, string alias, CancellationToken ct,
        IReadOnlyDictionary<string, string>? environment = null,
        Func<ContainerBuilder, ContainerBuilder>? compose = null)
    {
        var builder = TestContainers.Container(image)
            .WithName($"{alias}-bench-{Guid.NewGuid():N}")
            .WithNetwork(_network!)
            .WithNetworkAliases(alias)
            .WithPortBinding(8080, true)
            // Every server's /mcp asks for the deployment secret; a caller presents McpTestSecret.
            .WithEnvironment("MCP__SHAREDSECRET", McpTestSecret.Value)
            .WithCallTokensFromTheTestProcess()
            .WithWaitStrategy(Wait.ForUnixContainer().UntilExternalTcpPortIsAvailable(8080));

        builder = (environment ?? new Dictionary<string, string>())
            .Aggregate(builder, (b, kv) => b.WithEnvironment(kv.Key, kv.Value));
        builder = compose?.Invoke(builder) ?? builder;

        var container = builder.Build();
        await container.StartPatientlyAsync(ct);
        return container;
    }

    private static string EndpointFor(IContainer container)
        => $"http://{container.Hostname}:{container.GetMappedPublicPort(8080)}/mcp";

    public async Task DisposeAsync()
    {
        var containers = new[]
        {
            _mcpChannelSignalR,
            _mcpHomeassistant, _mcpIdealista, _mcpWebsearch, _mcpSandbox, _mcpVault,
            _homeAssistant, _redis,
        };
        foreach (var container in containers)
        {
            if (container is not null)
            {
                await container.DisposeAsync();
            }
        }
        if (_network is not null)
        {
            await _network.DeleteAsync();
        }
        if (_haMount is not null)
        {
            await _haMount.TryEmptyAsRootAsync(HomeAssistantSeed.ContainerImage);
            _haMount.Dispose();
        }
    }
}