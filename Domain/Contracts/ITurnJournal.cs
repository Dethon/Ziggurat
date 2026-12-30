using Domain.Conversations;

namespace Domain.Contracts;

// What each turn running now would leave of itself, written as it runs and forgotten once the turn is kept. The history
// holds nothing of a running turn, so this alone is left of one whose agent died in the middle of it.
public interface ITurnJournal
{
    Task BeginAsync(string key, TurnOnLine turn);

    // Nothing for a turn never begun here, or whose conversation was cleared or deleted since.
    Task AddAsync(string key, TurnProgress progress);
    Task ForgetAsync(string key);

    // Asked by an agent before it runs a turn of its own, when every one there is a dead agent's.
    Task<IReadOnlyList<JournaledTurn>> LeftAsync();
}