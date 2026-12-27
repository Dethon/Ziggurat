using Domain.Agents;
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

    // A person's messages no run took, stopped before their turn started or refused one: on the line as a turn that
    // ended so is. No agent is asked, since none may be there to ask. One deleted meanwhile is the store's to refuse.
    // retries: TurnOnLine's.
    public static async Task KeepUnansweredAsync(
        this IThreadStateStore store, AgentKey key, IReadOnlyList<ChatMessage> messages, TurnEnding ending, DateTimeOffset at,
        bool retries = true)
    {
        var line = key.ToString();
        var turn = new TurnOnLine(await store.GetMessagesAsync(line) ?? [], messages, retries);
        await store.KeepTurnAsync(line, turn, ending, [], at);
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