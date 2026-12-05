using System.Globalization;
using Domain.Contracts;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Clients.Video;

// A video the model reads, made small in the agent's own container: the file is written to a private
// scratch directory, read through the two demuxers phones and browsers record in and a local file
// alone (FfmpegTools), and the stretch asked for made into a small clip with its sound and a few
// sharp stills. The file is untrusted wherever it came from, so a read has a time budget, a few run at
// once, and nothing it wrote outlives it.
public sealed class FfmpegVideoReader(VideoReadSettings settings, VideoWork video, ILogger<FfmpegVideoReader> logger)
    : IMediaReader
{
    // Moments measured per still wanted, so each stretch of the window has a few to choose from.
    private const int SamplesPerStill = 4;

    private const string Unreadable = "The file could not be read as a video.";

    private readonly SemaphoreSlim _reading = new(Math.Max(1, settings.MaxConcurrent));

    public double WindowSeconds => settings.WindowSeconds;

    public long MaxSourceBytes => settings.MaxSourceBytes;

    public async Task<MediaReading> ReadAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> source, double fromSeconds, double? lengthSeconds, CancellationToken ct)
    {
        // A read waiting its turn has not started its time yet.
        await _reading.WaitAsync(ct);
        var work = Path.Combine(Path.GetTempPath(), $"video-read-{Guid.NewGuid():N}");
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
            try
            {
                Directory.CreateDirectory(work);
                return await ReadAsync(source, fromSeconds, lengthSeconds, work, budget.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new MediaReading.Refused(
                    $"Reading the video took longer than this host allows ({settings.TimeoutSeconds} seconds), "
                    + "pulling the file and making the stretch together. Tell the person it could not be watched.");
            }
            catch (VideoToolsUnavailableException e)
            {
                logger.LogWarning(e, "A video could not be read: the tools are unavailable");
                return new MediaReading.Refused("This host cannot read videos just now. Say so rather than guessing what it shows.");
            }
            catch (IOException e)
            {
                // The scratch directory could not be written: a full disk, a read-only container.
                logger.LogWarning(e, "A video could not be read: its scratch copy could not be written");
                return new MediaReading.Refused("This host cannot read videos just now. Say so rather than guessing what it shows.");
            }
        }
        finally
        {
            _reading.Release();
            TryDelete(work);
        }
    }

    private async Task<MediaReading> ReadAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> source, double from, double? length, string work, CancellationToken ct)
    {
        var original = Path.Combine(work, "original");
        await using (var file = File.Create(original))
        {
            await foreach (var chunk in source.WithCancellation(ct))
            {
                await file.WriteAsync(chunk, ct);
            }
        }

        if (await video.DurationAsync(original, ct) is not { } duration)
        {
            return new MediaReading.Refused(Unreadable);
        }

        if (from >= duration)
        {
            return new MediaReading.Refused(
                $"The video is {Seconds(duration)} seconds long; offset {Seconds(from)} is past its end.", duration);
        }

        var stretch = Math.Min(Math.Min(length ?? settings.WindowSeconds, settings.WindowSeconds), duration - from);
        if (await video.EncodeAsync(
                original, from, stretch, settings.MaxLines, keepSound: true, Path.Combine(work, "clip.mp4"), ct,
                settings.MaxFps, settings.MaxKbps) is not { } clip)
        {
            return new MediaReading.Refused(Unreadable, duration);
        }

        if (clip.LongLength > settings.MaxClipBytes)
        {
            return new MediaReading.Refused(
                $"That stretch is too large to show at once. Read a shorter one with limit.", duration);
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

        return new MediaReading.Made(duration, from, from + stretch, clip, stills);
    }

    private static string Seconds(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);

    private void TryDelete(string work)
    {
        try
        {
            if (Directory.Exists(work))
            {
                Directory.Delete(work, recursive: true);
            }
        }
        catch (IOException e)
        {
            logger.LogWarning(e, "A video read's scratch directory could not be deleted");
        }
    }
}