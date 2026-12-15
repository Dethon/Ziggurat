using Domain.Extensions;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// Continue: a turn that carries on one that was cut off — stopped, or out of room. The model is sent
// the conversation as it stands and picks it up where it stopped. The turn still has a message of its
// own, hidden — never drawn, counted or remembered — which says who carried it on and with what, and
// what it gets reads as the rest of the reply it continues. The model reads that message only where
// it must (AsRead).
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

    // The conversation as a model reads it. Continue's ask is words for it only after the reply's own
    // cut-off words: no model can be handed its own message to finish (Claude refuses a request that
    // ends on one), so there it is told to go on. After a tool's results, or the person's message, the
    // conversation is one any model carries on from, and the ask is not read. Decided by what the line
    // holds alone, so every later request reads the turn as the one that carried it on did. Of the line
    // the model reads: a failed turn is no part of it.
    public static IReadOnlyList<ChatMessage> AsRead(IReadOnlyList<ChatMessage> line)
    {
        if (!line.Any(m => m.IsContinuation()))
        {
            return line;
        }

        // A loop: whether an ask is read depends on the last message kept before it.
        var read = new List<ChatMessage>(line.Count);
        foreach (var message in line)
        {
            if (!message.IsContinuation() || read is [.., var before] && before.Role == ChatRole.Assistant)
            {
                read.Add(message);
            }
        }

        return read;
    }

    private static bool EndsAReply(ChatMessage message) =>
        message.Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(Transcript.TextOf(message));
}