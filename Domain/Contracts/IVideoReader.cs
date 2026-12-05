namespace Domain.Contracts;

// What a video file the model reads is made into before the model is shown it: a stretch of at most
// the reader's window, from the moment the model asked for, as a small clip with its sound and as a few
// sharp stills for a model that only sees pictures. The file's bytes come from wherever it sits (a
// mount, an outpost); what reads them runs in the agent's own container.
public interface IVideoReader
{
    // The longest stretch one read makes, in seconds.
    double WindowSeconds { get; }

    // The largest file it reads: every byte is pulled to be read, from whatever mount the file is on.
    long MaxSourceBytes { get; }

    Task<VideoReading> ReadAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> source, double fromSeconds, double? lengthSeconds, CancellationToken ct);
}

public abstract record VideoReading
{
    private VideoReading()
    {
    }

    // The stretch read, where it sits in the video, and the two ways it can be shown.
    public sealed record Made(
        double DurationSeconds, double FromSeconds, double ToSeconds, byte[] Clip, IReadOnlyList<VideoStill> Stills)
        : VideoReading;

    // Said to the model as it is: a file that is no video, a start past its end, a reader busy past its time.
    public sealed record Refused(string Reason, double? DurationSeconds = null) : VideoReading;
}

public sealed record VideoStill(double AtSeconds, byte[] Jpeg);