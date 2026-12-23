using Infrastructure.Clients.Video;
using McpServerSugary.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace McpServerSugary.Clips;

public abstract record PreparedClip
{
    // Said to her as written: the reason the meal could not be estimated from this clip.
    public sealed record Refused(string Reason) : PreparedClip;

    public sealed record Ready(byte[] Clip, IReadOnlyList<Still> Stills) : PreparedClip;
}

// A picture of the plate taken from the clip, and the moment of the clip it was taken at.
public sealed record Still(double At, byte[] Jpeg);

// What a clip from her phone becomes before anything is kept or sent: the one shape every model that
// watches video takes — H.264 in MP4, its short side at most 540 lines, no sound, at most twenty
// seconds — and about eight sharp stills spread over it, at the size the app shrinks a photo to, for
// a model that only sees pictures. The stills are taken from what the phone recorded, not from the
// shrunk clip, so they are as sharp as a photo would be.
//
// The sound is dropped here and never stored: what is said at the table is nobody's business. So is
// everything the phone wrote about the clip besides the picture (where it was filmed, on what).
public sealed class ClipProcessor(ClipSettings settings, VideoWork video, ILogger<ClipProcessor> logger)
{
    // A phone asked for twenty seconds stops a few frames later.
    private const double Grace = 0.5;

    // Moments looked at per still wanted, so each stretch of the clip has a few to choose from.
    private const int SamplesPerStill = 4;

    private const string Unreadable = "That clip could not be read. Film it again, or take a photo instead.";

    // Every run of the tools takes a few cores for seconds, so clips are read a few at a time; one waiting
    // its turn has not started its time yet.
    private readonly SemaphoreSlim _reading = new(Math.Max(1, settings.MaxConcurrent));

    public async Task<PreparedClip> PrepareAsync(IFormFile clip, CancellationToken ct)
    {
        var work = Path.Combine(Path.GetTempPath(), "sugary-clips", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var original = Path.Combine(work, "original");
            await using (var file = File.Create(original))
            {
                await clip.CopyToAsync(file, ct);
            }

            await _reading.WaitAsync(ct);
            try
            {
                // One budget for the whole clip, every run of the tools together: a dozen runs each
                // inside a budget of its own would keep the meal waiting a dozen times over.
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                budget.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
                return await PrepareAsync(original, work, budget.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new ReadToolsUnavailableException(
                    $"Reading one clip took longer than {settings.TimeoutSeconds} s");
            }
            finally
            {
                _reading.Release();
            }
        }
        finally
        {
            try
            {
                Directory.Delete(work, recursive: true);
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Removing the clip work directory {Directory} failed", work);
            }
        }
    }

    private async Task<PreparedClip> PrepareAsync(string original, string work, CancellationToken ct)
    {
        if (await video.DurationAsync(original, ct) is not { } seconds)
        {
            return new PreparedClip.Refused(Unreadable);
        }

        if (seconds > settings.MaxSeconds + Grace)
        {
            return new PreparedClip.Refused(
                $"The clip is {VideoWork.Number(Math.Round(seconds))} seconds long. Film at most " +
                $"{VideoWork.Number(settings.MaxSeconds)} seconds around the plate, or take a photo instead.");
        }

        if (await video.EncodeAsync(
                original, from: 0, settings.MaxSeconds, settings.MaxLines, keepSound: false,
                Path.Combine(work, "clip.mp4"), ct) is not { } normalised)
        {
            return new PreparedClip.Refused(Unreadable);
        }

        var length = Math.Min(seconds, settings.MaxSeconds);
        var moments = StillChoice.Pick(
            await video.SampleAsync(original, from: 0, length, settings.Stills * SamplesPerStill, ct), settings.Stills);
        var stills = new List<Still>();
        foreach (var (at, index) in moments.Select((at, i) => (at, i)))
        {
            if (await video.StillAsync(original, at, settings.StillEdge, Path.Combine(work, $"still-{index}.jpg"), ct) is { } jpeg)
            {
                stills.Add(new Still(at, jpeg));
            }
        }

        return stills.Count == 0
            ? new PreparedClip.Refused(Unreadable)
            : new PreparedClip.Ready(normalised, stills);
    }
}