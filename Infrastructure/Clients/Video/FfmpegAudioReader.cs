using System.Globalization;
using Domain.Contracts;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Clients.Video;

// A recording the model reads, made small in the agent's own container: read through the demuxers
// recordings come in and a local file alone (FfmpegTools.AudioInputLimits), and the stretch asked for
// made into mono MP3 at a voice's bitrate — the one format every model that hears takes. Only the first
// sound is kept: a cover picture is a video stream, and is left out with everything else the file says.
public sealed class FfmpegAudioReader(
    AudioReadSettings settings, FfmpegTools tools, ReadGate reads, ILogger<FfmpegAudioReader> logger)
    : IMediaReader
{
    private const string Unreadable = "The file could not be read as audio: it holds no sound there, or it is damaged.";

    public double WindowSeconds => settings.WindowSeconds;

    public long MaxSourceBytes => settings.MaxSourceBytes;

    // A recording has no stills, so there is nothing to make in place of its clip.
    public Task<MediaReading> ReadAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> source, MediaAsk ask, CancellationToken ct) =>
        reads.RunAsync("recording", settings.TimeoutSeconds, source,
            (original, work, budget) => ReadAsync(original, ask.FromSeconds, ask.LengthSeconds, work, budget),
            reason => new MediaReading.Refused(reason), logger, ct);

    // Also a video file's, once the video reader has found it holds only sound: the same scratch copy, the
    // same gate slot, the video's time budget. Null where there is no sound, in the file or in the stretch.
    internal async Task<MediaReading?> ReadFileAsync(
        string original, double from, double? length, string work, CancellationToken ct) =>
        await tools.DurationAsync(original, "audio", FfmpegTools.AudioInputLimits, ct) is { } duration
            ? await MakeAsync(original, duration, from, length, work, ct)
            : null;

    private async Task<MediaReading> ReadAsync(string original, double from, double? length, string work, CancellationToken ct) =>
        await ReadFileAsync(original, from, length, work, ct) ?? new MediaReading.Refused(Unreadable);

    private async Task<MediaReading?> MakeAsync(
        string original, double duration, double from, double? length, string work, CancellationToken ct)
    {
        if (from >= duration)
        {
            return new MediaReading.Refused(
                $"The recording is {Seconds(duration)} seconds long; offset {Seconds(from)} is past its end.", duration);
        }

        var stretch = Math.Min(Math.Min(length ?? settings.WindowSeconds, settings.WindowSeconds), duration - from);
        var output = Path.Combine(work, "clip.mp3");
        string[] seek = from > 0 ? ["-ss", Seconds(from)] : [];
        var made = await tools.FfmpegAsync(
        [
            .. FfmpegTools.AudioInputLimits, .. seek, "-i", original, "-t", Seconds(stretch),
            "-map", "0:a:0", "-vn", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
            "-ac", "1", "-ar", settings.SampleRate.ToString(CultureInfo.InvariantCulture),
            "-c:a", "libmp3lame", "-b:a", $"{settings.Kbps}k", "-f", "mp3", output
        ], ct);
        if (made.ExitCode != 0 || !File.Exists(output))
        {
            logger.LogInformation("A recording could not be made small: {Error}", made.Error);
            return new MediaReading.Refused(Unreadable, duration);
        }

        // Sound can stop before the file does, and what is made of nothing is still a file.
        if (await tools.DurationAsync(output, "audio", FfmpegTools.AudioInputLimits, ct) is null)
        {
            return null;
        }

        var clip = await File.ReadAllBytesAsync(output, ct);
        return clip.LongLength > settings.MaxClipBytes
            ? new MediaReading.Refused("That stretch is too large to play at once. Read a shorter one with limit.", duration)
            : new MediaReading.Made(duration, from, from + stretch, clip, []);
    }

    private static string Seconds(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}