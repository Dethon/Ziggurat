using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs;

namespace Infrastructure.StateManagers;

// A history's summary, one of the keys its conversation owns: kept as long as the history would be
// from the day it was written, and gone with it when the conversation is deleted or cleared. A worker's
// run has its own, removed and copied with the run (DeleteRunsAsync, CopyRunsAsync).
public sealed partial class RedisThreadStateStore : IConversationCompactions
{
    public static string CompactionKey(string historyKey) => $"agent-compaction:{Unprefixed(historyKey)}";

    public async Task<ConversationCompaction?> FindAsync(string history, CancellationToken ct) =>
        await _db.StringGetAsync(CompactionKey(history)) is { HasValue: true } kept
            ? JsonSerializer.Deserialize<ConversationCompaction>(kept.ToString())
            : null;

    public async Task KeepAsync(string history, ConversationCompaction compaction, CancellationToken ct) =>
        await _db.StringSetAsync(CompactionKey(history), JsonSerializer.Serialize(compaction), _expiration);
}