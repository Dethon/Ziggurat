using System.Globalization;
using Domain.Contracts;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Clients.Video;

// A video the model reads, made small in the agent's own container: read through the two demuxers
// phones and browsers record in and a local file alone (FfmpegTools), and the stretch asked for made
// into a small clip with its sound and a few sharp stills. Scratch, time budget and the few reads at
// once are ReadGate', shared with the recordings.
//
// A file holding sound and no picture — a browser records a voice as WebM — is handed to the recording's
// reader on the same scratch copy, so it is heard rather than refused and never pulled twice.
public sealed class FfmpegVideoReader(
    VideoReadSettings settings, VideoWork video, ReadGate reads, ILogger<FfmpegVideoReader> logger,
    FfmpegAudioReader? sound = null)
    : IMediaReader
{
    // Moments measured per still wanted, so each stretch of the window has a few to choose from.
    private const int SamplesPerStill = 4;

    private const string Unreadable = "The file could not be read as a video.";

    public double WindowSeconds => settings.WindowSeconds;

    public long MaxSourceBytes => settings.MaxSourceBytes;

    public Task<MediaReading> ReadAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> source, double fromSeconds, double? lengthSeconds, bool stillsOnly,
        CancellationToken ct) =>
        reads.RunAsync("video", settings.TimeoutSeconds, source,
            (original, work, budget) => ReadAsync(original, fromSeconds, lengthSeconds, stillsOnly, work, budget),
            reason => new MediaReading.Refused(reason), logger, ct);

    private async Task<MediaReading> ReadAsync(
        string original, double from, double? length, bool stillsOnly, string work, CancellationToken ct)
    {
        if (await video.DurationAsync(original, ct) is not { } duration)
        {
            return sound is not null && await sound.ReadFileAsync(original, from, length, work, ct) is { } heard
                ? heard is MediaReading.Made recording ? new MediaReading.Heard(recording) : heard
                : new MediaReading.Refused(Unreadable);
        }

        if (from >= duration)
        {
            return new MediaReading.Refused(
                $"The video is {Seconds(duration)} seconds long; offset {Seconds(from)} is past its end.", duration);
        }

        var stretch = Math.Min(Math.Min(length ?? settings.WindowSeconds, settings.WindowSeconds), duration - from);
        byte[]? clip = null;
        if (!stillsOnly)
        {
            clip = await video.EncodeAsync(
                original, from, stretch, settings.MaxLines, keepSound: true, Path.Combine(work, "clip.mp4"), ct,
                settings.MaxFps, settings.MaxKbps);
            if (clip is null)
            {
                return new MediaReading.Refused(Unreadable, duration);
            }

            if (clip.LongLength > settings.MaxClipBytes)
            {
                return new MediaReading.Refused(
                    "That stretch is too large to show at once. Read a shorter one with limit.", duration);
            }
        }

        var moments = StillChoice.Pick(
            await video.SampleAsync(original, from, stretch, settings.Stills * SamplesPerStill, ct), settings.Stills);
        var stills = new List<MediaStill>();
        foreach (var (at, index) in moments.Select((at, index) => (at, index)))
        {
            if (await video.StillAsync(original, at, settings.StillEdge, Path.Combine(work, $"still-{index}.jpg"), ct) is { } jpeg)
            {
                stills.Add(new MediaStill(at, jpeg));
            }
        }

        // Stills are all a picture model is shown: with none, there is nothing of the stretch to show it.
        return stillsOnly && stills.Count == 0
            ? new MediaReading.Refused(Unreadable, duration)
            : new MediaReading.Made(duration, from, from + stretch, clip, stills);
    }

    private static string Seconds(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);
}