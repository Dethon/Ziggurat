namespace Domain.DTOs.Metrics;

// One run of a built app's background script on the timer, under its household: how the one runner there is
// keeps up, and what of its time goes where. Never whose run it was nor anything it read, said or told; one
// that was judged to be none, or could not be run, publishes nothing.
public record BackgroundRunEvent : MetricEvent
{
    // Its slug and id, as its address has them.
    public required string App { get; init; }

    // How it ended: the apps runner's word for it, `done` or what went wrong.
    public required string Outcome { get; init; }

    // How long it held the runner, judging whose it was and starting its process included.
    public required long DurationMs { get; init; }

    // How long after it came due it began.
    public required long DelayMs { get; init; }
}

// Those of the apps runner's words that are read for what they mean.
public static class BackgroundRunOutcomes
{
    public const string Done = "done";

    // Out of the time it had.
    public const string Deadline = "deadline";
}