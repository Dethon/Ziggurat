using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Microsoft.Extensions.Logging;

namespace Domain.Channels;

// Which of the conversations a server keeps something of are gone, so that what it keeps can go
// too. Removing a workspace cannot be undone, so this names a conversation only on proof, and
// everything it cannot settle is kept until a later sweep:
//   - a conversation of an agent that is not this host's is not this host's to answer for;
//   - a built app's page calls share one workspace that is no conversation's;
//   - a conversation is there while the store knows it, a turn of it is running here, or a fire
//     is at work in its workspace;
//   - where nothing kept reads as there, the store is what is wrong (flushed, restored empty), but
//     for a server whose removal loses nothing (recoverable), where one thing kept is the usual case;
//   - a workspace a schedule or a watch still names is its fires', whatever became of the
//     conversation it was written in, and where a server that keeps delegations could not be
//     asked, nobody knows which those are.
public sealed class KeptConversationSweep(IThreadStateStore store, Func<ConversationRef, bool> runningHere, ILogger logger)
{
    public async Task<IReadOnlyList<ConversationRef>> GoneAsync(
        IReadOnlyList<ConversationRef> kept,
        bool recoverable,
        IReadOnlySet<string> agents,
        Func<CancellationToken, Task<IReadOnlyList<ConversationRef>?>> namedByDelegations,
        CancellationToken ct)
    {
        var answerable = kept
            .Where(c => agents.Contains(c.AgentId) && c.ConversationId != ConversationContext.NoConversation)
            .ToList();
        var known = await Task.WhenAll(answerable.Select(async c =>
        {
            return runningHere(c) || await store.IsKnownAsync(new AgentKey(c.ConversationId, c.AgentId), ct);
        }));
        var gone = answerable.Where((_, at) => !known[at]).ToList();
        if (gone.Count == 0)
        {
            return [];
        }

        if (!recoverable && gone.Count == answerable.Count)
        {
            logger.LogWarning(
                "None of the {Count} conversations a server keeps something of is known to the store; nothing is removed on that",
                gone.Count);
            return [];
        }

        if (await namedByDelegations(ct) is not { } named)
        {
            logger.LogInformation(
                "{Count} conversations are gone, but a server that keeps delegations could not be asked which workspaces they name; nothing is removed this time",
                gone.Count);
            return [];
        }

        return [.. gone.Except(named)];
    }
}