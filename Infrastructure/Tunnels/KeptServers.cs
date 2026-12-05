using Domain.DTOs.Tunnel;
using Domain.Outposts;
using Infrastructure.Agents;
using Infrastructure.Agents.Mcp;
using ModelContextProtocol.Client;

namespace Infrastructure.Tunnels;

// Every household's own tool server connected now, as the sweep dials one: down its tunnel, its
// calls signed for nobody and part of no conversation. An outpost is a person's machine and keeps
// nothing per conversation; a paused or closed tunnel is left for the next sweep.
public static class KeptServers
{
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
}