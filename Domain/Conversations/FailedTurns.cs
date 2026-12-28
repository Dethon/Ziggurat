using Domain.Extensions;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// The failed turns a line ends on, one after another: what a person said and what they were told instead of
// an answer. They are kept for the person and hidden from the model, until a retry takes the last one's place.
// A turn that failed after it said something was answered as far as it got, and its error alone is failed. One
// rule for the turn that retries one (TurnOnLine) and for every rewrite of the line (HistoryRewrite).
public static class FailedTurns
{
    // A line without them, as the model reads it and as a version keeps it.
    public static IReadOnlyList<ChatMessage> LeftOut(IEnumerable<ChatMessage> line) =>
        [.. line.Where(m => !m.IsFailedTurn())];

    // How many messages the line ends on are theirs.
    public static int CountAtTheEndOf(IReadOnlyList<ChatMessage> line) =>
        line.Reverse().TakeWhile(m => m.IsFailedTurn()).Count();

    // Whether the failed message there is of a turn that ends on what its person was told, wherever the line has gone
    // on since. One that is not lost that end to a rewrite.
    public static bool IsWhole(IReadOnlyList<ChatMessage> line, int at) =>
        line.Skip(at).TakeWhile(m => m.IsFailedTurn()).Any(IsWhatWasTold);

    // What a request retries: the failed turn the line ends on, where it names the last message of it (a page retries
    // a turn of several by its last), or is a Continue after one that failed or after a turn whose error alone did.
    // The same words are no sign of it: they may be somebody else's, or said a second time.
    public static FailedRetry? RetriedBy(IReadOnlyList<ChatMessage> request, IReadOnlyList<ChatMessage> line)
    {
        var last = LastOf(line);
        var asked = request.Where(m => m.Role == ChatRole.User).ToList();
        if (last.Count == 0 || asked.Count == 0)
        {
            return null;
        }

        var said = last.Where(m => m.Role == ChatRole.User).ToList();
        return said switch
        {
            [] => asked.All(m => m.IsContinuation()) ? new FailedRetry(last.Count, [], null) : null,
            [.. var earlier, var failed] => asked.Any(m => IsAgain(m, failed))
                ? new FailedRetry(last.Count, earlier, failed)
                : null
        };
    }

    public static bool IsAgain(ChatMessage message, ChatMessage failed) =>
        message.IsContinuation()
            ? failed.IsContinuation()
            : message.GetRetryOf() is { } name && (name == failed.GetEntryId() || name == failed.GetSentAs());

    // One turn alone — what its person said and what they were told — however many failed before it: a different
    // message sent after a failed turn leaves that turn where it is, and if it fails too, its own failure is the
    // turn a retry takes the place of. A skill loaded ahead of the answer, a call and its result between the
    // words and the error, is the turn's.
    private static IReadOnlyList<ChatMessage> LastOf(IReadOnlyList<ChatMessage> line)
    {
        var failed = line.TakeLast(CountAtTheEndOf(line)).ToList();
        return [.. failed.SkipLast(1).Reverse().TakeWhile(m => !IsWhatWasTold(m)).Reverse(), .. failed.TakeLast(1)];
    }

    private static bool IsWhatWasTold(ChatMessage message) =>
        message.Role == ChatRole.Assistant && !message.Contents.Any(c => c is FunctionCallContent);

    public static ChatMessage Failed(ChatMessage message)
    {
        var copy = message.Copied();
        copy.MarkFailedTurn();
        return copy;
    }

    public static ChatMessage Answered(ChatMessage message)
    {
        var copy = message.Copied();
        copy.UnmarkFailedTurn();
        return copy;
    }
}

// A retry of a failed turn: how many messages of the line's end it takes the place of, the person's earlier
// messages of that turn (still marked), which it answers too, and the one it says again (none for a turn carried on).
public sealed record FailedRetry(int Replaces, IReadOnlyList<ChatMessage> Earlier, ChatMessage? Again);