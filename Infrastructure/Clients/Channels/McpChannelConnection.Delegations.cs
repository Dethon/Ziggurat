using Domain.DTOs.Channel;
using Infrastructure.Agents.Mcp;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Clients.Channels;

public sealed partial class McpChannelConnection
{
    // Asked by the agent's sweep, of no turn. Whatever stops the server answering reads as "could
    // not be asked", never as a server that keeps nothing.
    public async Task<IReadOnlyList<ConversationRef>?> NamedWorkspacesAsync(CancellationToken ct)
    {
        if (Startable is not { } client)
        {
            return null;
        }

        try
        {
            return await DelegatedWorkspaces.NamedByAsync(
                client, await OffersToolAsync(client, ChannelProtocol.ListDelegationsTool, ct), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger?.LogInformation(
                "Channel {ChannelId} could not be asked which workspaces its delegations name: {Error}", ChannelId, ex.Message);
            return null;
        }
    }
}