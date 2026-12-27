using Domain.Exceptions;
using Microsoft.Extensions.AI;

namespace Domain.Conversations;

// How a turn ended, told once, as one value, by whoever knows it: its run says whether it was answered, failed
// or stopped (Of); its conversation group, which stopped ones it let go of (TurnSteering); and whoever stopped or
// refused it before a run took it, how it ended there (TurnKeeping.KeepUnansweredAsync).
public abstract record TurnEnding
{
    private TurnEnding()
    {
    }

    public sealed record Answered(IReadOnlyList<ChatMessage> Reply) : TurnEnding;

    // Said as far as it got, which is what streamed; or whole, where the stop landed as its last word arrived.
    public sealed record Stopped(IReadOnlyList<ChatMessage>? Whole = null) : TurnEnding;

    // Told: what the person was told instead of an answer.
    public sealed record Failed(string Told) : TurnEnding;

    // Stopped, its message given back to its sender: theirs to send again.
    public sealed record HandedBack : TurnEnding;

    // Stopped by the clear that discarded its conversation: it goes with it.
    public sealed record Cleared : TurnEnding;

    // What a run reached its history with. A stream the stop tore down may say so as a broken connection, and a
    // wait that ran out is a cancellation nobody asked for: whether the turn was stopped alone says which.
    public static TurnEnding Of(IEnumerable<ChatMessage>? reply, Exception? failure, bool stopped) => failure switch
    {
        null when stopped => new Stopped([.. reply ?? []]),
        null => new Answered([.. reply ?? []]),
        _ when stopped => new Stopped(),
        _ => new Failed(TurnFailure.Answer(failure))
    };
}