using System.Collections.Concurrent;
using Domain.Conversations;

namespace Infrastructure.Agents.ChatClients;

// The turns running in this process, by the key of the history each will be kept in, which holds nothing of them until
// they end: what a side chat reads the main chat's running reply from (RedisChatMessageStore).
public sealed class TurnsUnderWay
{
    private readonly ConcurrentDictionary<string, TurnOnLine> _turns = new();

    public TurnOnLine? Of(string history) => _turns.GetValueOrDefault(history);

    public void Begin(string history, TurnOnLine turn) => _turns[history] = turn;

    // That turn's alone: the conversation's next may have begun.
    public void End(string history, TurnOnLine turn) => _turns.TryRemove(KeyValuePair.Create(history, turn));
}