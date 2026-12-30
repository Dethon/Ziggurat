using System.Collections.Concurrent;
using Domain.Contracts;
using Domain.Conversations;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Agents.ChatClients;

// The turns running in this process, by the key of the history each will be kept in, which holds nothing of them until
// they end: what a side chat reads the main chat's running reply from (RedisChatMessageStore). Each is written to the
// journal as it goes, for the agent after this one should the process die (LostTurns).
public sealed class TurnsUnderWay(ITurnJournal? journal = null, ILogger? logger = null, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, TurnOnLine> _turns = new();

    public TurnOnLine? Of(string history) => _turns.GetValueOrDefault(history);

    public Task BeginAsync(string history, TurnOnLine turn)
    {
        _turns[history] = turn;
        return JournaledAsync(history, j => j.BeginAsync(history, turn));
    }

    // What the turn has done since it was last written down, if that is anything.
    public Task WentOnAsync(string history, TurnOnLine turn) =>
        journal is not null && turn.TakeProgress(_time.GetUtcNow()) is { } progress
            ? JournaledAsync(history, j => j.AddAsync(history, progress))
            : Task.CompletedTask;

    // That turn's alone: the conversation's next may have begun.
    public Task EndAsync(string history, TurnOnLine turn) =>
        _turns.TryRemove(KeyValuePair.Create(history, turn))
            ? JournaledAsync(history, j => j.ForgetAsync(history))
            : Task.CompletedTask;

    // A turn goes on without its journal, which only a crash would have read.
    private async Task JournaledAsync(string history, Func<ITurnJournal, Task> write)
    {
        if (journal is null)
        {
            return;
        }

        try
        {
            await write(journal);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "The journal of the turn of {History} could not be written", history);
        }
    }
}