using System.Text.Json;
using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.WebChat;
using Microsoft.Extensions.AI;
using StackExchange.Redis;

namespace Infrastructure.StateManagers;

// Household scoping: chat-hub.md. The '@' keeps household keys apart from the pre-household shape
// (`topic:{agentId}:...`), which the household migration's pattern matches. The conversation pointer has no
// household because the agent appending to a history knows only the conversation; its value names one.
//   RedisThreadStateStore.cs         a conversation's history line, its versions and its turn mark
//   RedisThreadStateStore.Keys.cs    every key's shape
//   RedisThreadStateStore.Topics.cs  a topic's record: saved, stamped by each write, read, archived, deleted
//   RedisThreadStateStore.Paging.cs  a space's topics paged off its orderings, and searched
//   TopicRecordScripts.cs            the Lua that patches a record in place
//   ChatHistoryProjection.cs         a history drawn as the transcript a reader is shown
public sealed partial class RedisThreadStateStore(
    IConnectionMultiplexer redis, RetentionSettings retention, TimeProvider time)
    : IThreadStateStore
{
    private readonly IDatabase _db = redis.GetDatabase();

    // One expiry for every key a topic owns, refreshed on each write, so a purge takes them all at once.
    private readonly TimeSpan _expiration = retention.PurgeHorizon;

    // How long a deleted conversation refuses what its stopped turn still writes: longer than any
    // turn takes to notice it was stopped, and short, since it is checked and not locked.
    private static readonly TimeSpan _deletedFor = TimeSpan.FromMinutes(10);

    private readonly TopicSearchDocuments _searchDocuments = new(redis, retention.PurgeHorizon);

    public async Task DeleteAsync(AgentKey key)
    {
        var history = key.ToString();
        // The mark first: the turn the deletion stopped is still winding down, and what it writes
        // on its way out (AppendMessagesAsync, MarkTurnInFlightAsync) must find it.
        await _db.StringSetAsync(DeletedKey(history), "1", _deletedFor);
        await _db.KeyDeleteAsync([history, VersionsKey(history), ClearedKey(history), TurnInFlightKey(history)]);
    }

    // The mark lives as long as the history it replaces would have: a cleared conversation nobody
    // returns to is purged at the same horizon as any other.
    public async Task ClearAsync(AgentKey key)
    {
        var history = key.ToString();
        await _db.StringSetAsync(ClearedKey(history), "1", _expiration);
        await _db.KeyDeleteAsync([history, VersionsKey(history)]);
    }

    public async Task<bool> IsKnownAsync(AgentKey key, CancellationToken ct = default)
    {
        var history = key.ToString();
        RedisKey[] marks = AgentKey.ChatConversationParts(history) is { } chat
            ? [history, TurnInFlightKey(history), ClearedKey(history), ConversationKey(chat.AgentId, chat.ChatId, chat.ThreadId)]
            : [history, TurnInFlightKey(history), ClearedKey(history)];
        return await _db.KeyExistsAsync(marks) > 0;
    }

    public async Task<ConversationHistory> GetConversationAsync(string key)
    {
        var (_, history) = await ReadConversationAsync(key);
        return history;
    }

    private async Task<(RedisValue[] Raw, ConversationHistory History)> ReadConversationAsync(string key)
    {
        var raw = await _db.ListRangeAsync(key);
        var fields = await _db.HashGetAllAsync(VersionsKey(key));
        return (raw, new ConversationHistory(
            [.. raw.Select(v => JsonSerializer.Deserialize<ChatMessage>(v.ToString())!)],
            fields.ToDictionary(f => f.Name.ToString(), f => JsonSerializer.Deserialize<SlotVersions>(f.Value.ToString())!)));
    }

    public async Task<RewriteOutcome> RewriteAsync(string key, HistoryRewrite rewrite)
    {
        var (raw, history) = await ReadConversationAsync(key);
        if (await _db.KeyExistsAsync(TurnInFlightKey(key)))
        {
            return new RewriteRefused(RewriteRefusal.TurnInFlight);
        }

        var outcome = HistoryRewrite.Apply(history, rewrite, time.GetUtcNow());
        if (outcome is not Rewritten { After: var after })
        {
            return outcome;
        }

        var transaction = _db.CreateTransaction();
        transaction.AddCondition(Condition.ListLengthEqual(key, raw.Length));
        if (raw.Length > 0)
        {
            transaction.AddCondition(Condition.ListIndexEqual(key, raw.Length - 1, raw[^1]));
        }

        transaction.AddCondition(Condition.KeyNotExists(TurnInFlightKey(key)));
        var versionsKey = VersionsKey(key);
        _ = transaction.KeyDeleteAsync([key, versionsKey]);
        if (after.Messages.Count > 0)
        {
            _ = transaction.ListRightPushAsync(key, Serialize(after.Messages));
            _ = transaction.KeyExpireAsync(key, _expiration);
        }

        if (after.Versions.Count > 0)
        {
            _ = transaction.HashSetAsync(versionsKey,
            [
                .. after.Versions.Select(v => new HashEntry(v.Key, JsonSerializer.Serialize(v.Value)))
            ]);
            _ = transaction.KeyExpireAsync(versionsKey, _expiration);
        }

        if (!await transaction.ExecuteAsync())
        {
            return new RewriteRefused(RewriteRefusal.Changed);
        }

        await RestampAsync(key, after.Messages);
        return outcome;
    }

    public async Task MarkTurnInFlightAsync(string key, TimeSpan expiry)
    {
        if (!await _db.KeyExistsAsync(DeletedKey(key)))
        {
            await _db.StringSetAsync(TurnInFlightKey(key), "1", expiry);
        }
    }

    public async Task ClearTurnInFlightAsync(string key) =>
        await _db.KeyDeleteAsync(TurnInFlightKey(key));

    public async Task<ChatMessage[]?> GetMessagesAsync(string key)
    {
        var values = await _db.ListRangeAsync(key);
        return values.Length == 0
            ? null
            : values.Select(v => JsonSerializer.Deserialize<ChatMessage>(v.ToString())!).ToArray();
    }

    public async Task<long> GetMessageCountAsync(string key)
    {
        return await _db.ListLengthAsync(key);
    }

    public async Task<ChatMessage[]?> GetTailMessagesAsync(string key, int maxCount)
    {
        var values = await _db.ListRangeAsync(key, -maxCount, -1);
        return values.Length == 0
            ? null
            : values.Select(v => JsonSerializer.Deserialize<ChatMessage>(v.ToString())!).ToArray();
    }

    public async Task SetMessagesAsync(string key, ChatMessage[] messages)
    {
        await _db.KeyDeleteAsync(key);
        if (messages.Length == 0)
        {
            return;
        }

        await _db.ListRightPushAsync(key, Serialize(messages));
        await _db.KeyExpireAsync(key, _expiration);
    }

    public async Task AppendMessagesAsync(string key, IReadOnlyList<ChatMessage> messages)
    {
        if (messages.Count == 0)
        {
            return;
        }

        if (await _db.KeyExistsAsync(DeletedKey(key)))
        {
            return;
        }

        // Record before line: a page that sees the turn in the history reads its row off the record next.
        await StampLastWriteAsync(key, messages);
        await _db.ListRightPushAsync(key, Serialize(messages));
        await _db.KeyExpireAsync(key, _expiration);
        await _db.KeyExpireAsync(VersionsKey(key), _expiration);
    }

    public async Task DropTailAsync(string key, int count)
    {
        if (count <= 0 || await GetTailMessagesAsync(key, count) is not { } dropped)
        {
            return;
        }

        await _db.ListTrimAsync(key, 0, -(dropped.Length + 1));
        if (AgentKey.ChatConversationParts(key) is not { } parts
            || await HolderAsync(parts.AgentId, parts.ChatId, parts.ThreadId) is not (var household, var topicId))
        {
            return;
        }

        await _db.ScriptEvaluateAsync(
            TopicRecordScripts.Uncount,
            [TopicKey(household, parts.AgentId, parts.ChatId, topicId)],
            [ChatHistoryProjection.Shown(dropped)]);
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct = default)
    {
        return await _db.KeyExistsAsync(key);
    }

    public async Task<IReadOnlyList<ChatHistoryMessage>> GetHistoryAsync(string agentId, long chatId, long threadId) =>
        ChatHistoryProjection.Project(
            await GetConversationAsync(new AgentKey($"{chatId}:{threadId}", agentId).ToString()), chatId, threadId);

    private static RedisValue[] Serialize(IReadOnlyList<ChatMessage> messages) =>
        messages.Select(m => (RedisValue)JsonSerializer.Serialize(m)).ToArray();
}