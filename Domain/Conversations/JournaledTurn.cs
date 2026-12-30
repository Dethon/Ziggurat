using Domain.Extensions;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// What a turn read and was asked as it began: how long its line was, its request, and a side chat's news (TurnOnLine).
public sealed record TurnOpening(int LineLength, IReadOnlyList<ChatMessage> Asked, IReadOnlyList<ChatMessage> News);

// What a turn went through since it last told it: what the run put after its request, and what it said and did. A message
// told in parts is one again by its id.
public sealed record TurnProgress(IReadOnlyList<ChatMessage> Added, IReadOnlyList<ChatMessage> Said);

// A turn as its journal has it (ITurnJournal).
public sealed record JournaledTurn(string Key, TurnOpening Opening, TurnProgress Progress)
{
    // Kept already, by an agent that died before it forgot the journal. A retry has the name of the failed message it
    // took the place of, and a reroll that of the message the line ended on.
    public bool IsOn(IReadOnlyList<ChatMessage> line) =>
        Opening.Asked.Where(m => m.Role == ChatRole.User).Any(asked =>
            asked.GetRetryOf() is { } failed
                ? line.Any(m => !m.IsFailedTurn() && (m.GetEntryId() == failed || m.GetSentAs() == failed))
                : line.Count > Opening.LineLength && line.Any(m => m.GetEntryId() == asked.GetEntryId()));

    // Its conversation was cleared or deleted while it ran, and what it left would bring that back.
    public bool OutlivedIts(IReadOnlyList<ChatMessage> line) => line.Count < Opening.LineLength;

    public TurnOnLine On(IReadOnlyList<ChatMessage> line)
    {
        var turn = new TurnOnLine([.. line.Take(Opening.LineLength)], Opening.Asked, Opening.News);
        turn.Resume(Progress.Said);
        return turn;
    }
}