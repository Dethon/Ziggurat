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

    // Whether the conversation's last turn was cut off, so a Continue has something to carry on.
    public static bool CanCarryOn(IReadOnlyList<ChatMessage> line) =>
        Turns(line) is [.., var last] && CutOffAt(last, endsTheLine: true) is not null;

    // The message each turn of the line was cut off at, for the turns that were: found by reference.
    public static IReadOnlySet<ChatMessage> CutOff(IReadOnlyList<ChatMessage> line)
    {
        var turns = Turns(line);
        return turns
            .Select((turn, at) => CutOffAt(turn, endsTheLine: at == turns.Count - 1))
            .OfType<ChatMessage>()
            .ToHashSet<ChatMessage>(ReferenceEqualityComparer.Instance);
    }

    // Asked: the message that began the turn, none for what a line holds before its first. Kept: what
    // the turn said and did. A Continue's ask is no part of that, nor is one that failed and what the
    // person was told of it.
    private sealed record Turn(ChatMessage? Asked, IReadOnlyList<ChatMessage> Kept);

    private static IReadOnlyList<Turn> Turns(IReadOnlyList<ChatMessage> line) =>
    [
        .. line.Index()
            .Where(x => x.Index == 0 || Transcript.StartsPersonsTurn(x.Item))
            .Select(x => Transcript.StartsPersonsTurn(x.Item)
                ? new Turn(x.Item, KeptFrom(line, x.Index + 1))
                : new Turn(null, KeptFrom(line, 0)))
    ];

    private static IReadOnlyList<ChatMessage> KeptFrom(IReadOnlyList<ChatMessage> line, int from) =>
    [
        .. line.Skip(from)
            .TakeWhile(m => !Transcript.StartsPersonsTurn(m))
            .Where(m => !m.IsContinuation() && !m.IsFailedTurn())
    ];

    // A turn stands as the last thing in it that says: a mark that it was cut (on a stopped turn's
    // last words, or on the last result it got when it had said none), or words that ended a reply.
    // One that kept nothing — stopped as its first call ran, or before the model said a thing — was
    // cut off at the message it never answered, while the line ends there: followed by another
    // message, the two went in together or the next was answered. A failed turn has its Retry, and a
    // summary asked for (/compact) is the host's to give.
    private static ChatMessage? CutOffAt(Turn turn, bool endsTheLine) =>
        turn.Kept.Count == 0
            ? endsTheLine && turn.Asked is { } unanswered && !unanswered.IsFailedTurn() && !unanswered.IsCompaction()
                ? unanswered
                : null
            : turn.Kept.LastOrDefault(m => m.IsInterrupted() || EndsAReply(m)) is { } last && last.IsInterrupted()
                ? last
                : null;

    // The message of what a cut-off reply kept that says it was cut off: its last words, where the page says a reply was
    // stopped; before a word, the last result it got, or nothing would say the turn can be carried on.
    public static ChatMessage? CutOffMarkOf(IReadOnlyList<ChatMessage> kept) => LastWordsOf(kept) ?? kept.LastOrDefault();

    public static ChatMessage? LastWordsOf(IReadOnlyList<ChatMessage> reply) =>
        reply.LastOrDefault(m => m.Role == ChatRole.Assistant && !string.IsNullOrEmpty(m.Text));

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