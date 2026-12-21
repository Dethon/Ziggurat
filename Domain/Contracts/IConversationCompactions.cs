using Domain.DTOs;

namespace Domain.Contracts;

// Where a history's summary rests between the request that wrote it and every later one that reads the
// history through it, under the key the history itself is kept by (IThreadStateStore): a conversation's,
// or a run one of its workers left (WorkerRunKey). One a history, the latest: a summary is written of
// the one before it and what came since. It is the conversation's, gone when that is deleted or
// cleared, its runs' with it.
public interface IConversationCompactions
{
    Task<ConversationCompaction?> FindAsync(string history, CancellationToken ct);

    Task KeepAsync(string history, ConversationCompaction compaction, CancellationToken ct);
}