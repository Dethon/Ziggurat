using Domain.Agents;
using Domain.DTOs;

namespace Domain.Contracts;

// Where a conversation's summary rests between the request that wrote it and every later one that
// reads the conversation through it. One a conversation, the latest: a summary is written of the
// one before it and what came since. It is the conversation's, gone when that is deleted or cleared.
public interface IConversationCompactions
{
    Task<ConversationCompaction?> FindAsync(AgentKey conversation, CancellationToken ct);

    Task KeepAsync(AgentKey conversation, ConversationCompaction compaction, CancellationToken ct);
}