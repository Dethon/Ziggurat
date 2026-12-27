using Domain.Contracts;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// Writes what a turn leaves on its conversation's line, for the run that ended and for messages no run took alike.
public static class TurnKeeping
{
    // Added: TurnOnLine.End's.
    public static async Task<TurnOutcome> KeepTurnAsync(
        this IThreadStateStore store, string key, TurnOnLine turn, TurnEnding ending, IReadOnlyList<ChatMessage> added,
        DateTimeOffset at)
    {
        var outcome = await store.TakenOffAsync(key, turn, ending, added, at);
        if (outcome is TurnKept { Append: var append })
        {
            await store.AppendMessagesAsync(key, append);
        }

        return outcome;
    }

    // What the turn leaves, with what it replaces off the line already. A schedule may deliver between the look at
    // the line and the trim, which then takes nothing: the line is looked at again, and holds more than the turn
    // read, of which a turn never takes any.
    private static async Task<TurnOutcome> TakenOffAsync(
        this IThreadStateStore store, string key, TurnOnLine turn, TurnEnding ending, IReadOnlyList<ChatMessage> added,
        DateTimeOffset at)
    {
        if (turn.LastRead is not { } last)
        {
            return turn.End(ending, added, [], at);
        }

        TurnOutcome outcome;
        do
        {
            outcome = turn.End(ending, added, await store.GetMessagesFromAsync(key, last), at);
        } while (outcome is TurnKept { Drop: > 0 and var drop } && !await store.DropTailAsync(key, drop, last + 1));

        return outcome;
    }
}