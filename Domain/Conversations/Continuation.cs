using Domain.Extensions;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// Continue: a turn that carries on one that was cut off — stopped, or out of room. Its ask is hidden —
// never drawn, counted or remembered — and what it gets is the rest of the turn it continues.
public static class Continuation
{
    public const string Instruction =
        "Continue your previous reply exactly where it stopped. Do not repeat anything you already said, "
        + "and do not acknowledge this instruction.";

    // Whether the conversation's last turn was cut off, so a Continue has something to carry on. A
    // failed turn is not: its Retry answers it again in its place.
    public static bool CanCarryOn(IReadOnlyList<ChatMessage> line) =>
        line.ToList().FindLastIndex(Transcript.StartsPersonsTurn) is var asked and >= 0
        && !line[asked].IsFailedTurn()
        && CutOffAt(line.Skip(asked + 1)) is not null;

    // The message each turn of the line was cut off at, for the turns that were: found by reference.
    public static IReadOnlySet<ChatMessage> CutOff(IReadOnlyList<ChatMessage> line) =>
        line.Index()
            .Where(x => x.Index == 0 || Transcript.StartsPersonsTurn(x.Item))
            .Select(x => CutOffAt(line.Skip(Transcript.StartsPersonsTurn(x.Item) ? x.Index + 1 : 0)))
            .OfType<ChatMessage>()
            .ToHashSet<ChatMessage>(ReferenceEqualityComparer.Instance);

    // A turn stands as the last thing in it that says: a mark that it was cut (on a stopped turn's
    // last words, or on the last result it got when it had said none), or words that ended a reply.
    // What a Continue went on to say is its turn's, and a Continue that failed said nothing.
    private static ChatMessage? CutOffAt(IEnumerable<ChatMessage> turn) =>
        turn.TakeWhile(m => !Transcript.StartsPersonsTurn(m))
            .LastOrDefault(m => !m.IsContinuation() && !m.IsFailedTurn() && (m.IsInterrupted() || EndsAReply(m)))
            is { } last && last.IsInterrupted()
            ? last
            : null;

    private static bool EndsAReply(ChatMessage message) =>
        message.Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(Transcript.TextOf(message));
}