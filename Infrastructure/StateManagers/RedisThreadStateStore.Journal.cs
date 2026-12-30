using System.Text.Json;
using Domain.Contracts;
using Domain.Conversations;
using Microsoft.Extensions.AI;
using StackExchange.Redis;

namespace Infrastructure.StateManagers;

// The turns running now, each a list beside its conversation's line: what it began with, then each step it finished.
public sealed partial class RedisThreadStateStore : ITurnJournal
{
    private const string JournalsKey = "agent-journals";

    // Longer than an agent that crashed stays down. Each step puts it off again.
    private static readonly TimeSpan _journalExpiry = TimeSpan.FromDays(1);

    public static string JournalKey(string historyKey) => $"agent-journal:{Unprefixed(historyKey)}";

    private sealed record JournalEntry(TurnOpening? Opening = null, TurnProgress? Progress = null);

    // A worker's run is found by the call that asked for it, which a turn that was lost keeps nothing of, and a session
    // with no conversation is read by nobody again.
    private static bool IsJournaled(string key) => key.StartsWith(HistoryPrefix, StringComparison.Ordinal);

    public async Task BeginAsync(string key, TurnOnLine turn)
    {
        if (!IsJournaled(key) || await _db.KeyExistsAsync(DeletedKey(key)))
        {
            return;
        }

        var transaction = _db.CreateTransaction();
        _ = transaction.KeyDeleteAsync(JournalKey(key));
        _ = transaction.ListRightPushAsync(JournalKey(key), Written(new JournalEntry(Opening: turn.Opening)));
        _ = transaction.KeyExpireAsync(JournalKey(key), _journalExpiry);
        _ = transaction.SetAddAsync(JournalsKey, key);
        await transaction.ExecuteAsync();
    }

    public async Task AddAsync(string key, TurnProgress progress)
    {
        if (await _db.ListRightPushAsync(JournalKey(key), Written(new JournalEntry(Progress: progress)), When.Exists) > 0)
        {
            await _db.KeyExpireAsync(JournalKey(key), _journalExpiry);
        }
    }

    public async Task ForgetAsync(string key)
    {
        await _db.KeyDeleteAsync(JournalKey(key));
        await _db.SetRemoveAsync(JournalsKey, key);
    }

    public async Task<IReadOnlyList<JournaledTurn>> LeftAsync()
    {
        var keys = (await _db.SetMembersAsync(JournalsKey)).Select(key => key.ToString()).ToList();
        var left = await Task.WhenAll(keys.Select(async key => (Key: key, Turn: await JournaledAsync(key))));
        await Task.WhenAll(left.Where(l => l.Turn is null).Select(l => _db.SetRemoveAsync(JournalsKey, l.Key)));
        return [.. left.Select(l => l.Turn).OfType<JournaledTurn>()];
    }

    private async Task<JournaledTurn?> JournaledAsync(string key)
    {
        var entries = (await _db.ListRangeAsync(JournalKey(key)))
            .Select(raw => JsonSerializer.Deserialize<JournalEntry>(raw.ToString(), ConversationJson.Options)!)
            .ToList();
        if (entries is not [{ Opening: { } opening }, ..])
        {
            return null;
        }

        var steps = entries.Select(e => e.Progress).OfType<TurnProgress>().ToList();
        return new JournaledTurn(key, opening, new TurnProgress(all(s => s.Added), all(s => s.Said)));

        IReadOnlyList<ChatMessage> all(Func<TurnProgress, IReadOnlyList<ChatMessage>> of) => [.. steps.SelectMany(of)];
    }

    private static RedisValue Written(JournalEntry entry) => JsonSerializer.Serialize(entry, ConversationJson.Options);
}