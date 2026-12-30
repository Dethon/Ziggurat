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
//   RedisThreadStateStore.Journal.cs the turns running now, for the agent after one that died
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
        await _db.KeyDeleteAsync(
        [
            history, VersionsKey(history), ClearedKey(history), TurnInFlightKey(history), CompactionKey(history),
            JournalKey(history), UsageKey(history), RedisApprovalWaivers.KeyOf(key.ConversationId)
        ]);
        await DeleteRunsAsync(history);
    }

    // The mark lives as long as the history it replaces would have: a cleared conversation nobody
    // returns to is purged at the same horizon as any other.
    public async Task ClearAsync(AgentKey key)
    {
        var history = key.ToString();
        await _db.StringSetAsync(ClearedKey(history), "1", _expiration);
        await _db.KeyDeleteAsync([history, VersionsKey(history), CompactionKey(history), JournalKey(history), UsageKey(history)]);
        await DeleteRunsAsync(history);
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
            [.. raw.Select(Read)],
            fields.ToDictionary(f => f.Name.ToString(), f => JsonSerializer.Deserialize<SlotVersions>(f.Value.ToString(), ConversationJson.Options)!)));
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

        var compaction = await FindAsync(key, CancellationToken.None);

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
                .. after.Versions.Select(v => new HashEntry(v.Key, JsonSerializer.Serialize(v.Value, ConversationJson.Options)))
            ]);
            _ = transaction.KeyExpireAsync(versionsKey, _expiration);
        }

        if (compaction is not null)
        {
            _ = transaction.StringSetAsync(
                CompactionKey(key),
                JsonSerializer.Serialize(CompactedConversation.AfterRewrite(history.Messages, after.Messages, compaction)),
                _expiration);
        }

        if (!await transaction.ExecuteAsync())
        {
            return new RewriteRefused(RewriteRefusal.Changed);
        }

        await RestampAsync(key, after.Messages);
        await KeepRunsAsync(key);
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
            : values.Select(Read).ToArray();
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
            : values.Select(Read).ToArray();
    }

    public async Task<ChatMessage[]> GetMessagesFromAsync(string key, int index) =>
        [.. (await _db.ListRangeAsync(key, index)).Select(Read)];

    public async Task SetMessagesAsync(string key, ChatMessage[] messages)
    {
        await _db.KeyDeleteAsync(key);
        if (messages.Length == 0)
        {
            return;
        }

        await _db.ListRightPushAsync(key, Serialize(messages));
        await _db.KeyExpireAsync(key, _expiration);
        await KeepRunsAsync(key);
    }

    public async Task AppendMessagesAsync(string key, IReadOnlyList<ChatMessage> messages)
    {
        if (messages.Count == 0)
        {
            return;
        }

        // A worker's run is its conversation's: not kept once that is deleted, and found by it from here on.
        var runOf = WorkerRunKey.ParentOf(key);
        if (await _db.KeyExistsAsync(DeletedKey(runOf ?? key)))
        {
            return;
        }

        if (runOf is not null)
        {
            await _db.SetAddAsync(RunsKey(runOf), key);
            await _db.KeyExpireAsync(RunsKey(runOf), _expiration);
        }

        // Record before line: a page that sees the turn in the history reads its row off the record next.
        await StampLastWriteAsync(key, messages);
        await _db.ListRightPushAsync(key, Serialize(messages));
        await _db.KeyExpireAsync(key, _expiration);
        await _db.KeyExpireAsync(VersionsKey(key), _expiration);
        if (runOf is null)
        {
            await KeepRunsAsync(key);
        }
    }

    private async Task<RedisKey[]> RunsOfAsync(string history) =>
        [.. (await _db.SetMembersAsync(RunsKey(history))).Select(run => (RedisKey)run.ToString())];

    // One expiry for every key a conversation owns: a run nothing has added to since is still read by the
    // page and may still be continued, for as long as its conversation is written to.
    private async Task KeepRunsAsync(string history)
    {
        if (await RunsOfAsync(history) is { Length: > 0 } runs)
        {
            await Task.WhenAll(runs.Append(RunsKey(history)).Select(run => _db.KeyExpireAsync(run, _expiration)));
        }
    }

    private async Task DeleteRunsAsync(string history)
    {
        var runs = await RunsOfAsync(history);
        await _db.KeyDeleteAsync(
        [
            .. runs, .. runs.Select(run => (RedisKey)TurnInFlightKey(run.ToString())),
            .. runs.Select(run => (RedisKey)CompactionKey(run.ToString())), RunsKey(history)
        ]);
    }

    public async Task CopyRunsAsync(AgentKey from, AgentKey to)
    {
        var copies = (await RunsOfAsync(from.ToString()))
            .Select(run => run.ToString())
            .Select(run => (From: run, To: run[..^from.ToString().Length] + to))
            .ToList();
        // A loop: each copy is a read and then a write of what was read. The run is copied whole, so the
        // summary it is read through stands for the copy as it does for the run.
        foreach (var (source, copy) in copies)
        {
            if (await _db.ListRangeAsync(source) is { Length: > 0 } line)
            {
                await _db.ListRightPushAsync(copy, line);
                await _db.KeyExpireAsync(copy, _expiration);
                await _db.SetAddAsync(RunsKey(to.ToString()), copy);
                if (await _db.StringGetAsync(CompactionKey(source)) is { HasValue: true } summary)
                {
                    await _db.StringSetAsync(CompactionKey(copy), summary, _expiration);
                }
            }
        }

        await _db.KeyExpireAsync(RunsKey(to.ToString()), _expiration);
    }

    public async Task BeginAsideAsync(AgentKey main, AgentKey side)
    {
        var (from, to) = (main.ToString(), side.ToString());
        if (SideChatLine.Of(await GetMessagesAsync(from) ?? []) is not { Count: > 0 } line)
        {
            return;
        }

        var begin = _db.CreateTransaction();
        begin.AddCondition(Condition.KeyNotExists(to));
        _ = begin.ListRightPushAsync(to, Serialize(line));
        _ = begin.KeyExpireAsync(to, _expiration);
        if (!await begin.ExecuteAsync())
        {
            return;
        }

        await CopyRunsAsync(main, side);
        if (await FindAsync(from, CancellationToken.None) is { } summary)
        {
            await KeepAsync(to, summary, CancellationToken.None);
        }
    }

    // What each call that ran a worker had it do, read off the runs the conversation keeps, each with
    // where its own summary says it was summarised.
    private async Task<IReadOnlyDictionary<string, IReadOnlyList<WorkerStep>>> WorkersOfAsync(string history)
    {
        var runs = await Task.WhenAll((await RunsOfAsync(history)).Select(async run => (
            Line: await _db.ListRangeAsync(run),
            Marks: (await FindAsync(run.ToString(), CancellationToken.None))?.Marks)));
        return runs
            .SelectMany(run => WorkerSteps.ByCall(
                [.. run.Line.Select(Read)], run.Marks))
            .GroupBy(part => part.Key)
            .ToDictionary(g => g.Key, g => g.Last().Value);
    }

    public async Task<bool> DropTailAsync(string key, int count, int lineLength)
    {
        if (count <= 0 || await GetTailMessagesAsync(key, count) is not { } dropped)
        {
            return true;
        }

        var trim = _db.CreateTransaction();
        trim.AddCondition(Condition.ListLengthEqual(key, lineLength));
        _ = trim.ListTrimAsync(key, 0, -(dropped.Length + 1));
        if (!await trim.ExecuteAsync())
        {
            return false;
        }

        if (AgentKey.ChatConversationParts(key) is not { } parts
            || await HolderAsync(parts.AgentId, parts.ChatId, parts.ThreadId) is not (var household, var topicId))
        {
            return true;
        }

        await _db.ScriptEvaluateAsync(
            TopicRecordScripts.Uncount,
            [TopicKey(household, parts.AgentId, parts.ChatId, topicId)],
            [ChatHistoryProjection.Shown(dropped)]);
        return true;
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct = default)
    {
        return await _db.KeyExistsAsync(key);
    }

    public async Task<IReadOnlyList<ChatHistoryMessage>> GetHistoryAsync(string agentId, long chatId, long threadId)
    {
        var history = new AgentKey($"{chatId}:{threadId}", agentId).ToString();
        return ChatHistoryProjection.Project(
            await GetConversationAsync(history), chatId, threadId, await WorkersOfAsync(history),
            (await FindAsync(history, CancellationToken.None))?.Marks);
    }

    // What a worker did is all detail, so its runs are not read at all.
    public async Task<IReadOnlyList<ChatHistoryMessage>> GetHistoryOutlineAsync(string agentId, long chatId, long threadId)
    {
        var history = new AgentKey($"{chatId}:{threadId}", agentId).ToString();
        return ChatHistoryProjection.Project(
            await GetConversationAsync(history), chatId, threadId,
            compacted: (await FindAsync(history, CancellationToken.None))?.Marks, outlined: true);
    }

    public async Task<IReadOnlyList<EntrySteps>> GetStepsAsync(
        string agentId, long chatId, long threadId, IReadOnlyList<string> entryIds)
    {
        var history = new AgentKey($"{chatId}:{threadId}", agentId).ToString();
        return ChatHistoryProjection.StepsOf(
            (await GetConversationAsync(history)).Messages, chatId, threadId, entryIds, await WorkersOfAsync(history),
            (await FindAsync(history, CancellationToken.None))?.Marks);
    }

    private static RedisValue[] Serialize(IReadOnlyList<ChatMessage> messages) =>
        messages.Select(m => (RedisValue)JsonSerializer.Serialize(m, ConversationJson.Options)).ToArray();

    private static ChatMessage Read(RedisValue message) =>
        JsonSerializer.Deserialize<ChatMessage>(message.ToString(), ConversationJson.Options)!;
}