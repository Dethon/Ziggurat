namespace Domain.Contracts;

// What a video or audio file the model reads is made into before the model is shown it: a stretch of
// at most the reader's window, from the moment the model asked for, as a small clip with its sound —
// and, of a video, a few sharp stills for a model that only sees pictures. The file's bytes come from
// wherever it sits (a mount, an outpost); what reads them runs in the agent's own container. One reader
// per kind, each with its own window: a minute of video costs what ten of audio do.
public interface IMediaReader
{
    // The longest stretch one read makes, in seconds.
    double WindowSeconds { get; }

    // The largest file it reads: every byte is pulled to be read, from whatever mount the file is on.
    long MaxSourceBytes { get; }

    // stillsOnly: the model sees pictures and not video, so a reader that makes stills makes them alone and
    // no clip, which would never be sent. A reader that makes no stills (a recording's) ignores it.
    Task<MediaReading> ReadAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> source, double fromSeconds, double? lengthSeconds, bool stillsOnly,
        CancellationToken ct);
}

// The host's two readers, registered as one: a video's and a recording's.
public sealed record MediaReaders(IMediaReader Video, IMediaReader Audio);

public abstract record MediaReading
{
    private MediaReading()
    {
    }

    // The stretch read, where it sits in the file, and the ways it can be shown (an audio's has no stills;
    // a video read for stills alone has no clip).
    public sealed record Made(
        double DurationSeconds, double FromSeconds, double ToSeconds, byte[]? Clip, IReadOnlyList<MediaStill> Stills)
        : MediaReading;

    // A file read as a video that holds only sound — what a browser records a voice in — read in the same
    // pass as the recording it is, over a recording's window.
    public sealed record Heard(Made Recording) : MediaReading;

    // Said to the model as it is: a file of the wrong kind, a start past its end, a reader past its time.
    public sealed record Refused(string Reason, double? DurationSeconds = null) : MediaReading;
}

public sealed record MediaStill(double AtSeconds, byte[] Jpeg);