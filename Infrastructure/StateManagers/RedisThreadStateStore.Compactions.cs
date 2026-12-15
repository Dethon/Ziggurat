using System.Text.Json;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;

namespace Infrastructure.StateManagers;

// A conversation's summary, one of the keys it owns: kept as long as its history would be from the
// day it was written, and gone with the history when the conversation is deleted or cleared.
public sealed partial class RedisThreadStateStore : IConversationCompactions
{
    public static string CompactionKey(string historyKey) => $"agent-compaction:{Unprefixed(historyKey)}";

    public async Task<ConversationCompaction?> FindAsync(AgentKey conversation, CancellationToken ct) =>
        await _db.StringGetAsync(CompactionKey(conversation.ToString())) is { HasValue: true } kept
            ? JsonSerializer.Deserialize<ConversationCompaction>(kept.ToString())
            : null;

    public async Task KeepAsync(AgentKey conversation, ConversationCompaction compaction, CancellationToken ct) =>
        await _db.StringSetAsync(CompactionKey(conversation.ToString()), JsonSerializer.Serialize(compaction), _expiration);
}