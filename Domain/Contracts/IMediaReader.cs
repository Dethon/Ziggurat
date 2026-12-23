using Domain.DTOs.FileSystem;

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

    Task<MediaReading> ReadAsync(IAsyncEnumerable<ReadOnlyMemory<byte>> source, MediaAsk ask, CancellationToken ct);

    // What the file says of itself, from as little of it as says so: null where it cannot be told, as for a
    // recording, most of whose containers state no length a part of the file would give away.
    Task<FsVideoInfo?> DescribeAsync(MediaSource source, CancellationToken ct) => Task.FromResult<FsVideoInfo?>(null);
}

// A file on a mount, read from any byte on: a video's length and size are written at its start or its end.
public sealed record MediaSource(long SizeBytes, Func<long, IAsyncEnumerable<ReadOnlyMemory<byte>>> From);

// Which stretch of a file a read asks for, and how it is to be shown. A recording has only the stretch.
public sealed record MediaAsk(double FromSeconds = 0, double? LengthSeconds = null)
{
    // The model sees pictures and not video, so a reader that makes stills makes them alone and no clip,
    // which would never be sent.
    public bool StillsOnly { get; init; }

    // How many stills a second, evenly spaced, each what was on screen at its moment. Null is a few sharp
    // ones chosen from the stretch. Asked of a stills-only read alone: a clip has a rate of its own.
    public double? FramesPerSecond { get; init; }

    // The longer side of each still, in pixels; null is the reader's own.
    public int? FrameSize { get; init; }

    // A video's sound apart from its picture too, over the same stretch.
    public bool Sound { get; init; }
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
        : MediaReading
    {
        // A video's sound apart, as MP3, where it was asked for and the video has some.
        public byte[]? Sound { get; init; }
    }

    // A file read as a video that holds only sound — what a browser records a voice in — read in the same
    // pass as the recording it is, over a recording's window.
    public sealed record Heard(Made Recording) : MediaReading;

    // Said to the model as it is: a file of the wrong kind, a start past its end, a reader past its time.
    public sealed record Refused(string Reason, double? DurationSeconds = null) : MediaReading;
}

public sealed record MediaStill(double AtSeconds, byte[] Jpeg);