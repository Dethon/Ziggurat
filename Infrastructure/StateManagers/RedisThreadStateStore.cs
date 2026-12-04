using System.Text.Json;
using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.WebChat;
using Microsoft.Extensions.AI;
using StackExchange.Redis;

namespace Infrastructure.StateManagers;

// A topic is its household's, and every key holding one says whose: the record, the space's two orderings and
// the search document (TopicSearchDocuments). A page, a search and a read by id all name the household, so one
// household is never answered with another's topic. The '@' keeps these keys apart from the shape before
// households (`topic:{agentId}:...`, `topics:{agentId}:{slug}`), so the household migration's pattern for what
// is still unmoved never matches a household's.
//
// The conversation's pointer to its topic is the one key with no household, deliberately: a conversation's id
// is the same whichever household holds it, and the agent appending to a history knows only that. Its value
// names the household beside the topic, and whoever asks by conversation still applies TopicViewer. Histories
// are keyed by conversation too. A topic of a turn acting for nobody is kept under NoHousehold, which no viewer
// is of, so nobody lists or searches it.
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

    // Every key a topic owns carries the same expiry, refreshed on every write, so a purge takes the whole
    // conversation at once rather than in pieces.
    private readonly TimeSpan _expiration = retention.PurgeHorizon;

    private readonly TopicSearchDocuments _searchDocuments = new(redis, retention.PurgeHorizon);

    public async Task DeleteAsync(AgentKey key)
    {
        var history = key.ToString();
        await _db.KeyDeleteAsync([history, VersionsKey(history)]);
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

    // Read, decided in Domain, then written only if the line is still the one read and no turn began
    // meanwhile: the read's two checks made again inside the transaction.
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

    public async Task MarkTurnInFlightAsync(string key, TimeSpan expiry) =>
        await _db.StringSetAsync(TurnInFlightKey(key), "1", expiry);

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

        // The record first, then the line: a page that sees the turn in the history reads its row off the
        // record next, and a row read between a push and a later stamp kept the old preview.
        await StampLastWriteAsync(key, messages);
        await _db.ListRightPushAsync(key, Serialize(messages));
        await _db.KeyExpireAsync(key, _expiration);

        // The versions beside the line live as long as it does.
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