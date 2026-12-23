using System.Globalization;
using System.Runtime.CompilerServices;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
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

    private const int LeastFrameSize = 16;

    private const string Unreadable = "The file could not be read as a video.";

    // Its own turn: a look at a file's ends is a moment's work, and never waits behind a video being made small.
    // Its time is for the wait too, since the mount another look reads may be a slow one.
    private readonly ReadGate _looks = new(settings.MaxConcurrent);

    public double WindowSeconds => settings.WindowSeconds;

    public long MaxSourceBytes => settings.MaxSourceBytes;

    public Task<MediaReading> ReadAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> source, MediaAsk ask, CancellationToken ct) =>
        reads.RunAsync("video", settings.TimeoutSeconds, source,
            (original, work, budget) => ReadAsync(original, ask, work, budget),
            reason => new MediaReading.Refused(reason), logger, ct);

    // Its start first, which is all a browser's or a film's file takes, and its end where the start says
    // nothing: what is between them is left as a hole in the scratch copy, and never pulled.
    public async Task<FsVideoInfo?> DescribeAsync(MediaSource source, CancellationToken ct)
    {
        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        time.CancelAfter(TimeSpan.FromSeconds(settings.DetailTimeoutSeconds));
        try
        {
            return await LookAsync(source, time.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private Task<FsVideoInfo?> LookAsync(MediaSource source, CancellationToken ct) =>
        _looks.RunAsync<FsVideoInfo?>("video", settings.DetailTimeoutSeconds, UpToAsync(source.From(0), settings.DetailBytes, ct),
            async (ends, _, budget) =>
            {
                var whole = source.SizeBytes <= settings.DetailBytes;
                var told = await video.DetailsAsync(ends, whole, budget);
                if (told is not null || whole)
                {
                    return told;
                }

                var end = Math.Max(settings.DetailBytes, source.SizeBytes - settings.DetailBytes);
                await using (var file = File.OpenWrite(ends))
                {
                    file.Position = end;
                    // To its bound too: a file still being written, or one its mount says less of than there is.
                    await foreach (var chunk in UpToAsync(source.From(end), settings.DetailBytes, budget))
                    {
                        await file.WriteAsync(chunk, budget);
                    }
                }

                return await video.DetailsAsync(ends, whole: end == settings.DetailBytes, budget);
            },
            _ => null, logger, ct);

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> UpToAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> source, long most, [EnumeratorCancellation] CancellationToken ct)
    {
        var left = most;
        await foreach (var chunk in source.WithCancellation(ct))
        {
            yield return chunk[..(int)Math.Min(left, chunk.Length)];
            left -= chunk.Length;
            if (left <= 0)
            {
                yield break;
            }
        }
    }

    private async Task<MediaReading> ReadAsync(
        string original, MediaAsk ask, string work, CancellationToken ct)
    {
        var (from, length, stillsOnly) = (ask.FromSeconds, ask.LengthSeconds, ask.StillsOnly);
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

        // A rate asked for is bounded by how many frames one read shows, not by the clip's window: a slow one
        // looks a long video over.
        double? rate = stillsOnly && ask.FramesPerSecond is > 0 and var asked ? Math.Min(asked, settings.MaxFramesPerSecond) : null;
        // With its sound, it is also no longer than one read of a recording.
        var window = Math.Min(
            rate is { } perSecond ? settings.MaxFrames / perSecond : settings.WindowSeconds,
            ask.Sound && sound is not null ? sound.WindowSeconds : double.MaxValue);
        var stretch = Math.Min(Math.Min(length ?? window, window), duration - from);
        var edge = Math.Clamp(ask.FrameSize ?? settings.StillEdge, LeastFrameSize, settings.MaxFrameSize);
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

        var stills = rate is { } often
            ? await video.FramesAsync(original, from, stretch, often, edge, work, ct)
            : await SharpestAsync(original, from, stretch, edge, work, ct);
        if (rate is not null && stills.Sum(still => still.Jpeg.LongLength) > settings.MaxClipBytes)
        {
            return new MediaReading.Refused(
                "Those frames are too large to show at once. Ask for smaller or fewer frames, or a shorter stretch.", duration);
        }

        // Stills are all a picture model is shown: with none, there is nothing of the stretch to show it.
        if (stillsOnly && stills.Count == 0)
        {
            return new MediaReading.Refused(Unreadable, duration);
        }

        var apart = ask.Sound && sound is not null ? await sound.ReadFileAsync(original, from, stretch, work, ct) : null;
        return apart is MediaReading.Refused
            ? new MediaReading.Refused("The video's sound could not be read. Read it without, for its picture alone.", duration)
            : new MediaReading.Made(duration, from, from + stretch, clip, stills) { Sound = (apart as MediaReading.Made)?.Clip };
    }

    private async Task<IReadOnlyList<MediaStill>> SharpestAsync(
        string original, double from, double stretch, int edge, string work, CancellationToken ct)
    {
        var moments = StillChoice.Pick(
            await video.SampleAsync(original, from, stretch, settings.Stills * SamplesPerStill, ct), settings.Stills);
        var stills = new List<MediaStill>();
        foreach (var (at, index) in moments.Select((at, index) => (at, index)))
        {
            if (await video.StillAsync(original, at, edge, Path.Combine(work, $"still-{index}.jpg"), ct) is { } jpeg)
            {
                stills.Add(new MediaStill(at, jpeg));
            }
        }

        return stills;
    }

    private static string Seconds(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);
}