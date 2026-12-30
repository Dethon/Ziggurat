using Domain.DTOs;
using Domain.DTOs.Tunnel;
using Domain.Outposts;
using Infrastructure.Agents;
using Infrastructure.Agents.Mcp;
using ModelContextProtocol.Client;

namespace Infrastructure.Tunnels;

// The servers the sweep asks, as it dials one: its calls signed for nobody and part of no conversation.
public static class KeptServers
{
    // Every household's own tool server connected now, down its tunnel. An outpost is a person's machine
    // and keeps nothing per conversation; a paused or closed tunnel is left for the next sweep.
    public static IReadOnlyList<KeptServer> Connected(TunnelRegistry registry, CallTokens tokens) =>
    [
        .. registry.Open
            .Where(tunnel => tunnel.IsConnected
                             && HouseholdServerNames.ServesTools(tunnel.ServerName)
                             && OutpostServerName.NameOf(tunnel.ServerName) is null)
            .Select(tunnel => new KeptServer(
                tunnel.TenantId,
                tunnel.ServerName,
                ct => McpClient.CreateAsync(McpClientManager.TransportFor(tunnel.Endpoint, tokens), cancellationToken: ct),
                tunnel.Home))
    ];

    // Those the deployment runs for every household that keep anything of a conversation. What the apps server
    // keeps outlives its removal: a working copy's unpublished work stays as a commit of its app's.
    public static IReadOnlyList<KeptServer> OfEveryHousehold(SharedServers shared, McpCredentials credentials, CallTokens tokens) =>
        shared.Apps is { } apps
            ?
            [
                new KeptServer(null, "apps",
                    ct => McpClient.CreateAsync(
                        McpClientManager.TransportFor(McpServerEndpoint.Of(apps, credentials.For), tokens), cancellationToken: ct),
                    Recoverable: true)
            ]
            : [];
}