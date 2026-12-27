using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.Exceptions;
using Domain.Security.Signing;

namespace Infrastructure.Agents.Mcp;

// The workspaces a household's schedules and watches name, read off every server that could keep
// one for it: the deployment's channel servers and that household's own. The claims are read
// unverified, which is safe only because a name read here can only ever keep a workspace.
//
// Null wherever one of them could not be asked. A household that holds a credential for a channel
// server of its own is counted even while that server has never connected: its watches are there
// all the same.
public sealed class DelegatedWorkspaces(
    IConnectionSet<IChannelConnection> channels,
    IReadOnlyList<OwnChannelServer> ownChannelServers,
    Func<string, CancellationToken, Task<IReadOnlyList<string>>> householdsHolding)
{
    public async Task<IReadOnlyList<ConversationRef>?> OfAsync(string household, CancellationToken ct)
    {
        var serving = channels
            .Where(c => HouseholdChannels.HouseholdOf(c) is var of && (of.IsEvery || of.HouseholdId == household))
            .ToList();
        var own = serving
            .Where(c => !HouseholdChannels.HouseholdOf(c).IsEvery)
            .Select(c => c.ChannelId)
            .ToHashSet(StringComparer.Ordinal);
        try
        {
            var unopened = await Task.WhenAll(ownChannelServers
                .Where(server => !own.Contains(server.ChannelId))
                .Select(async server => (await householdsHolding(server.ServerName, ct)).Contains(household)));
            if (unopened.Any(held => held))
            {
                return null;
            }
        }
        catch (AccountsUnavailableException)
        {
            return null;
        }

        var kept = await Task.WhenAll(serving.Select(c => c is IKeepsDelegations keeper
            ? keeper.KeptAsync(ct)
            : Task.FromResult<IReadOnlyList<StoredDelegation>?>([])));
        return kept.Any(k => k is null)
            ? null
            :
            [
                .. kept.SelectMany(k => k!)
                    .Select(stored => Delegation.Unverified(stored.Token)?.Workspace)
                    .OfType<ConversationRef>()
                    .Distinct()
            ];
    }
}

// A channel endpoint that names a household's own server: every household's server of that name.
public sealed record OwnChannelServer(string ChannelId, string ServerName);