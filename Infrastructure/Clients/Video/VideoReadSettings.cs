namespace Infrastructure.Clients.Video;

// How a video the model reads is made small. One host's tunables (the agent's), so they live in its
// appsettings alone.
public sealed record VideoReadSettings
{
    public string Ffmpeg { get; init; } = "ffmpeg";

    public string Ffprobe { get; init; } = "ffprobe";

    // How many threads each stage of an ffmpeg run may use.
    public int Threads { get; init; } = FfmpegTools.DefaultThreads;

    // The largest file read: each read pulls the whole file from its mount (an outpost's over the
    // tunnel), and every stretch read pulls it again.
    public long MaxSourceBytes { get; init; } = 512L * 1024 * 1024;

    // The longest stretch one read shows: about a minute of a video model's ~260 tokens a second.
    public double WindowSeconds { get; init; } = 60;

    // The short side of the clip shown, and how often its picture changes: a video model samples about
    // a frame a second, so ten is plenty and keeps a minute small.
    public int MaxLines { get; init; } = 480;

    public int MaxFps { get; init; } = 10;

    // A ceiling on the picture's bitrate, so a minute of busy footage stays a few megabytes: the clip
    // is uploaded again on every tool round while it is in view.
    public int MaxKbps { get; init; } = 600;

    // A clip past this is not shown at all; with the ceiling above it is never reached by a minute.
    public long MaxClipBytes { get; init; } = 8L * 1024 * 1024;

    // What a model that only sees pictures gets instead: a few sharp stills spread over the stretch.
    public int Stills { get; init; } = 8;

    public int StillEdge { get; init; } = 1024;

    // The most frames one read shows where the model says how often it wants them; a rate that asks for more
    // of a stretch is shown the start of it. Under every vendor's pictures in a request, so one read fits.
    public int MaxFrames { get; init; } = 60;

    public double MaxFramesPerSecond { get; init; } = 30;

    // The largest a frame may be asked for, for small text on a large screen: what every vendor takes of a
    // picture among many.
    public int MaxFrameSize { get; init; } = 2000;

    // How much of a file's start, and then of its end, is read to say what it is (file_info): the end only
    // where the start does not say, since a phone writes it last. Some 12 bytes a frame and
    // 200 a second of sound, so this covers about two hours of film.
    public int DetailBytes { get; init; } = 4 * 1024 * 1024;

    public int DetailTimeoutSeconds { get; init; } = 10;

    // One read, every run of the tools together; and how many run at once, each on a few cores — every
    // read's, a recording's too (ReadGate).
    public int TimeoutSeconds { get; init; } = 180;

    public int MaxConcurrent { get; init; } = 2;
}