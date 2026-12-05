using System.Globalization;
using System.Text.Json;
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
    // watch. The container's own length where it states one, and otherwise the last frame's time,
    // since a browser's recorder writes WebM without it.
    public async Task<double?> DurationAsync(string path, CancellationToken ct)
    {
        var probe = await tools.ProbeAsync(
            ["-show_entries", "format=duration:stream=codec_type", "-of", "json", path], ct);
        if (probe.ExitCode != 0)
        {
            return null;
        }

        // A probe that answers with nothing it can read has said no more than one that failed.
        using var read = Json(probe.Output);
        if (read?.RootElement is not { ValueKind: JsonValueKind.Object } root)
        {
            return null;
        }

        var hasPicture = root.TryGetProperty("streams", out var streams)
                         && streams.ValueKind == JsonValueKind.Array
                         && streams.EnumerateArray().Any(s =>
                             s.ValueKind == JsonValueKind.Object
                             && s.TryGetProperty("codec_type", out var type)
                             && type.ValueKind == JsonValueKind.String
                             && type.GetString() == "video");
        if (!hasPicture)
        {
            return null;
        }

        if (root.TryGetProperty("format", out var format)
            && format.ValueKind == JsonValueKind.Object
            && format.TryGetProperty("duration", out var stated)
            && stated.ValueKind == JsonValueKind.String
            && Parse(stated.GetString()) is { } duration)
        {
            return duration;
        }

        var packets = await tools.ProbeAsync(
            ["-select_streams", "v:0", "-show_entries", "packet=pts_time", "-of", "csv=p=0", path], ct);
        var times = packets.Output.Split('\n').Select(line => Parse(line.Trim().TrimEnd(','))).OfType<double>().ToList();
        return times.Count > 0 ? times.Max() : null;
    }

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
            "-vf", $"scale=w='min({edge},iw)':h='min({edge},ih)':force_original_aspect_ratio=decrease",
            "-q:v", "3", "-f", "mjpeg", output
        ], ct);
        if (run.ExitCode != 0 || !File.Exists(output) || new FileInfo(output).Length == 0)
        {
            logger.LogInformation("No still could be taken at {At} s: {Error}", at, run.Error);
            return null;
        }

        return await File.ReadAllBytesAsync(output, ct);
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

    private static string LongSide(int edge) =>
        $"scale=w='if(gte(iw,ih),{edge},-2)':h='if(gte(iw,ih),-2,{edge})'";

    private static JsonDocument? Json(string text)
    {
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static double? Parse(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
}