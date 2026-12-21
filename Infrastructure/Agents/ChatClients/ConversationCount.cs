using Domain.Agents;
using Domain.Contracts;

namespace Infrastructure.Agents.ChatClients;

// Where a chat client's requests are counted (IConversationUsages): the conversation that pays for
// them, and whether they are rounds of that conversation's own turns, which say what it reads as. A
// worker's are not: its run is paid for by the conversation that ran it and is no part of what that
// conversation's model reads. A client whose requests are kept nowhere is given none.
public sealed record ConversationCount(IConversationUsages Kept, string Conversation, bool OwnRounds)
{
    // history: the key the client's requests are kept under (AgentSpec.OwnHistory), a conversation's or
    // a worker's run's.
    public static ConversationCount Of(IConversationUsages kept, string history) =>
        WorkerRunKey.ParentOf(history) is { } ranIt
            ? Of(kept, ranIt) with { OwnRounds = false }
            : new ConversationCount(kept, history, OwnRounds: true);
}