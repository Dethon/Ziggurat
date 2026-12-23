using System.Globalization;
using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Clients.Video;

// What a video is asked and made into, one ffmpeg run each, for a recipe to put together: how long it
// is, how sharp it is at a few moments of a stretch, a still at one moment, and a stretch made into the
// one shape every model that watches video takes — H.264 in MP4, its short side held to a number of
// lines. Sugary's meal clip and a video the model reads are two recipes over these.
//
// Everything the container wrote about the video besides picture and sound (where it was filmed, on
// what) is left out of whatever is made.
public sealed class VideoWork(FfmpegTools tools, ILogger<VideoWork> logger)
{
    // Null when the file is not a video at all: not a container phones record in, or nothing in it to
    // watch.
    public Task<double?> DurationAsync(string path, CancellationToken ct) =>
        tools.DurationAsync(path, "video", FfmpegTools.InputLimits, ct);

    private static readonly JsonSerializerOptions _probed = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    // What the file says of itself, null where it is not one that says anything. `whole` is false for a file
    // whose middle is missing: a length is then told only where the container states it, since one recorded a
    // piece at a time (a fragmented MP4) is as long as the pieces that are there.
    public async Task<FsVideoInfo?> DetailsAsync(string path, bool whole, CancellationToken ct)
    {
        var probe = await tools.ProbeAsync(
        [
            "-show_entries",
            "format=format_name,duration:stream=codec_type,width,height,avg_frame_rate,nb_frames"
            + ":stream_disposition=attached_pic:stream_side_data=rotation",
            "-of", "json", path
        ], ct);
        if (probe.ExitCode != 0 || Probed(probe.Output) is not { Streams: { } streams } file)
        {
            return null;
        }

        // A film's cover is a picture among its streams, and no video.
        var picture = streams.FirstOrDefault(s => s is { CodecType: "video", Disposition: not { AttachedPic: 1 } });
        var sound = streams.Any(s => s.CodecType == "audio");
        if (picture is null && !sound)
        {
            return null;
        }

        var stated = whole
                     || file.Format?.FormatName?.Contains("matroska", StringComparison.Ordinal) == true
                     || streams.Any(s => FfmpegTools.Parse(s.NbFrames) > 0);
        var turned = picture?.SideDataList?.Any(d => Math.Abs(d.Rotation ?? 0) is > 45 and < 135) == true;
        return new FsVideoInfo
        {
            DurationSeconds = stated && Parse(file.Format?.Duration) is { } seconds ? Math.Round(seconds, 1) : null,
            Width = turned ? picture?.Height : picture?.Width,
            Height = turned ? picture?.Width : picture?.Height,
            FramesPerSecond = Rate(picture?.AvgFrameRate),
            HasSound = sound
        };
    }

    // A rate as ffprobe writes one: 30000/1001, or 0/0 where it cannot tell.
    private static double? Rate(string? written) =>
        written?.Split('/') is [var frames, var seconds] && Parse(frames) is > 0 and var over && Parse(seconds) is > 0 and var under
            ? Math.Round(over / under, 2)
            : null;

    private static ProbedFile? Probed(string output)
    {
        try
        {
            return JsonSerializer.Deserialize<ProbedFile>(output, _probed);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record ProbedFile(IReadOnlyList<ProbedStream>? Streams, ProbedFormat? Format);

    private sealed record ProbedFormat(string? FormatName, string? Duration);

    private sealed record ProbedStream(
        string? CodecType, int? Width, int? Height, string? AvgFrameRate, string? NbFrames,
        ProbedDisposition? Disposition, IReadOnlyList<ProbedSideData>? SideDataList);

    private sealed record ProbedDisposition(int AttachedPic);

    private sealed record ProbedSideData(double? Rotation);

    // How blurred the stretch is at `samples` moments, measured on a small copy of each frame since
    // only the comparison between them matters. Moments are the video's own times.
    public async Task<IReadOnlyList<FrameSample>> SampleAsync(
        string path, double from, double length, int samples, CancellationToken ct)
    {
        var rate = Math.Clamp(samples / Math.Max(length, 0.1), 0.5, 10);
        var run = await tools.FfmpegAsync(
        [
            .. FfmpegTools.InputLimits, .. Seek(from), "-t", Number(length), "-i", path,
            "-map", "0:v:0", "-an",
            "-vf", $"fps={Number(rate)},{LongSide(640)},blurdetect,metadata=print:file=-",
            "-f", "null", "-"
        ], ct);
        if (run.ExitCode != 0)
        {
            logger.LogInformation("A video's frames could not be measured: {Error}", run.Error);
        }

        // A seek restarts the stretch's clock at zero, so the moments are moved back to the video's own.
        return [.. Samples(run.Output).Select(s => s with { At = s.At + from })];
    }

    // One frame at a moment of the video, its longest edge at most `edge`, as a JPEG.
    public async Task<byte[]?> StillAsync(string path, double at, int edge, string output, CancellationToken ct)
    {
        var run = await tools.FfmpegAsync(
        [
            .. FfmpegTools.InputLimits, "-ss", Number(at), "-i", path,
            "-map", "0:v:0", "-frames:v", "1", "-map_metadata", "-1",
            "-vf", Within(edge),
            "-q:v", "3", "-f", "mjpeg", output
        ], ct);
        if (run.ExitCode != 0 || !File.Exists(output) || new FileInfo(output).Length == 0)
        {
            logger.LogInformation("No still could be taken at {At} s: {Error}", at, run.Error);
            return null;
        }

        return await File.ReadAllBytesAsync(output, ct);
    }

    // Frames further apart than this are each sought on their own: reading a long video through to pick a few
    // out of it takes longer than a read may.
    private const double SoughtApartFrom = 5;

    // The stretch as frames evenly spaced from its start, `rate` a second, each what was on screen at its
    // moment. A stretch whose picture ends before it does gives the frames there are.
    public async Task<IReadOnlyList<MediaStill>> FramesAsync(
        string path, double from, double length, double rate, int edge, string work, CancellationToken ct)
    {
        var count = Math.Max(1, (int)Math.Ceiling(length * rate - 1e-6));
        if (1 / rate <= SoughtApartFrom)
        {
            return await FramesFromAsync(path, from, rate, count, edge, work, ct);
        }

        var frames = new List<MediaStill>(count);
        for (var index = 0; index < count; index++)
        {
            frames.AddRange(await FramesFromAsync(path, from + index / rate, 1, 1, edge, work, ct));
        }

        return frames;
    }

    // Read from the key frame before the start, and each frame's time rounded up to the next moment asked for:
    // so a moment is given the last frame drawn by then. A screen recording draws one only when something
    // changes, and sought or rounded the ordinary way it answers with the frame still to come.
    private async Task<IReadOnlyList<MediaStill>> FramesFromAsync(
        string path, double from, double rate, int count, int edge, string work, CancellationToken ct)
    {
        var made = Directory.CreateDirectory(Path.Combine(work, $"frames-{Guid.NewGuid():N}")).FullName;
        var perSecond = rate.ToString("0.######", CultureInfo.InvariantCulture);
        var run = await tools.FfmpegAsync(
        [
            .. FfmpegTools.InputLimits, "-noaccurate_seek", "-ss", Number(from), "-i", path,
            "-map", "0:v:0", "-map_metadata", "-1", "-vf", $"fps={perSecond}:round=up:start_time=0,{Within(edge)}",
            "-frames:v", count.ToString(CultureInfo.InvariantCulture), "-q:v", "3", "-f", "image2", Path.Combine(made, "%05d.jpg")
        ], ct);
        if (run.ExitCode != 0)
        {
            logger.LogInformation("Frames could not be taken from {From} s: {Error}", from, run.Error);
        }

        var frames = new List<MediaStill>(count);
        foreach (var (file, index) in Directory.GetFiles(made).Order(StringComparer.Ordinal).Select((file, index) => (file, index)))
        {
            frames.Add(new MediaStill(Math.Round(from + index / rate, 3), await File.ReadAllBytesAsync(file, ct)));
        }

        return frames;
    }

    // A stretch of the video made small: H.264 in MP4, its short side at most `lines`, at most `maxFps`
    // frames a second, its bitrate held under `maxKbps` where one is given, and its sound as a small mono
    // AAC track when it keeps one. Null when ffmpeg could not make it.
    public async Task<byte[]?> EncodeAsync(
        string path, double from, double length, int lines, bool keepSound, string output, CancellationToken ct,
        int maxFps = 30, int? maxKbps = null)
    {
        string[] ceiling = maxKbps is { } kbps ? ["-maxrate", $"{kbps}k", "-bufsize", $"{kbps * 2}k"] : [];
        string[] sound = keepSound
            ? ["-map", "0:a:0?", "-c:a", "aac", "-b:a", "48k", "-ac", "1"]
            : ["-an"];
        var made = await tools.FfmpegAsync(
        [
            .. FfmpegTools.InputLimits, .. Seek(from), "-i", path,
            "-t", Number(length),
            "-map", "0:v:0", .. sound, "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
            "-vf", ShortSide(lines), "-fpsmax", maxFps.ToString(CultureInfo.InvariantCulture),
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "28", .. ceiling, "-pix_fmt", "yuv420p",
            "-movflags", "+faststart", "-f", "mp4", output
        ], ct);
        if (made.ExitCode != 0 || !File.Exists(output))
        {
            logger.LogInformation("A video could not be made small: {Error}", made.Error);
            return null;
        }

        return await File.ReadAllBytesAsync(output, ct);
    }

    public static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    // No seek at the start, so a recipe reading from the beginning runs exactly as it always did.
    private static string[] Seek(double from) => from > 0 ? ["-ss", Number(from)] : [];

    // metadata=print writes each frame's time on one line and what blurdetect measured on the next.
    private static List<FrameSample> Samples(string printed)
    {
        var samples = new List<FrameSample>();
        double? at = null;
        foreach (var line in printed.Split('\n').Select(l => l.Trim()))
        {
            var time = line.IndexOf("pts_time:", StringComparison.Ordinal);
            if (time >= 0)
            {
                at = Parse(line[(time + "pts_time:".Length)..].Split(' ', StringSplitOptions.RemoveEmptyEntries)[0]);
            }
            else if (line.StartsWith("lavfi.blur=", StringComparison.Ordinal) && at is { } moment)
            {
                samples.Add(new FrameSample(moment, Parse(line["lavfi.blur=".Length..]) ?? double.NaN));
                at = null;
            }
        }

        return samples;
    }

    // The short side held to `lines` and never enlarged, the other following it, both even as H.264
    // wants. A phone held upright is turned upright before this (ffmpeg applies the rotation flag),
    // so a portrait video stays portrait.
    private static string ShortSide(int lines) =>
        $"scale=w='if(gte(iw,ih),-2,min({lines},trunc(iw/2)*2))':h='if(gte(iw,ih),min({lines},trunc(ih/2)*2),-2)'";

    // Its longer side at most `edge`, and never enlarged.
    private static string Within(int edge) =>
        $"scale=w='min({edge},iw)':h='min({edge},ih)':force_original_aspect_ratio=decrease";

    private static string LongSide(int edge) =>
        $"scale=w='if(gte(iw,ih),{edge},-2)':h='if(gte(iw,ih),-2,{edge})'";

    private static double? Parse(string? text) => FfmpegTools.Parse(text);
}