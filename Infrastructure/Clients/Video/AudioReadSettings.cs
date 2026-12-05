namespace Infrastructure.Clients.Video;

// How a recording the model reads is made small. One host's tunables (the agent's), so they live in its
// appsettings alone; the tools, and how many reads run at once, are videoReading's.
public sealed record AudioReadSettings
{
    // The largest file read: each read pulls the whole file from its mount, and every stretch again.
    public long MaxSourceBytes { get; init; } = 512L * 1024 * 1024;

    // The longest stretch one read plays: ten minutes is ~19k tokens to a model billing ~32 a second.
    public double WindowSeconds { get; init; } = 600;

    // Mono MP3 at a voice's bitrate: ten minutes is about 2.4 MB, uploaded again every round in view.
    public int Kbps { get; init; } = 32;

    public int SampleRate { get; init; } = 22050;

    // A clip past this is not played at all; with the bitrate above a full window never reaches it.
    public long MaxClipBytes { get; init; } = 8L * 1024 * 1024;

    public int TimeoutSeconds { get; init; } = 180;
}