using Accounts.Admin;
using Domain.DTOs.Tunnel;

namespace Accounts.Tunnels;

// Which of a household's own servers are connected now. The relay that knows lives in the agent, in
// its serving process alone, so this asks the agent's own listing (ConnectedServers.Path) as the
// operator's list-household-servers does. Null where it could not be asked, which a page shows as
// unknown rather than as nothing connected.
public sealed class ConnectedServersClient(RunningAgent agent)
{
    public Task<IReadOnlyList<ConnectedServer>?> ListAsync(string householdId, CancellationToken ct) =>
        agent.AskAsync<IReadOnlyList<ConnectedServer>>(ConnectedServers.For(householdId), ct);
}