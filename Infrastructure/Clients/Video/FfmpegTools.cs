using System.Globalization;
using System.Text.Json;

namespace Infrastructure.Clients.Video;

// The two tools a video or a recording is read and made with, run as processes of the host's image.
// Every input is read through the demuxers its kind is recorded in alone and from a local file alone,
// so a file shaped as a playlist or a concat list cannot make ffmpeg read anything but the file itself.
// The input is always a file the caller wrote, never somebody's path.
public sealed class FfmpegTools(string ffmpeg = "ffmpeg", string ffprobe = "ffprobe", int threads = FfmpegTools.DefaultThreads)
{
    // Left alone ffmpeg takes every core it finds, and what else runs on the machine waits for it. Held at
    // each stage, so a run that reads, scales and encodes may use a few times this for a moment.
    public const int DefaultThreads = 4;

    private readonly string _threads = Math.Max(1, threads).ToString(CultureInfo.InvariantCulture);

    // What phones and browsers record video in: QuickTime/MP4 and Matroska/WebM.
    public static readonly string[] InputLimits =
        ["-format_whitelist", "mov,matroska", "-protocol_whitelist", "file"];

    // What recorders, phones, messengers and browsers write sound in: MP3, MP4/M4A, ADTS AAC, WAV, Ogg,
    // FLAC, and WebM (Matroska), which the video list opens already.
    public static readonly string[] AudioInputLimits =
        ["-format_whitelist", "mp3,mov,aac,wav,ogg,flac,matroska", "-protocol_whitelist", "file"];

    public Task<ToolProcess.Run> ProbeAsync(IEnumerable<string> arguments, CancellationToken ct, IReadOnlyList<string>? limits = null) =>
        ToolProcess.RunAsync(ffprobe, ["-v", "error", .. limits ?? InputLimits, .. arguments], ct);

    // Null when the file holds no `streamType` stream ("video", "audio") or is in no container `limits`
    // opens. The container's own length where it states one, and otherwise the last packet's time,
    // since a browser's recorder writes WebM without it.
    public async Task<double?> DurationAsync(
        string path, string streamType, IReadOnlyList<string> limits, CancellationToken ct)
    {
        var probe = await ProbeAsync(["-show_entries", "format=duration:stream=codec_type", "-of", "json", path], ct, limits);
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

        var holds = root.TryGetProperty("streams", out var streams)
                    && streams.ValueKind == JsonValueKind.Array
                    && streams.EnumerateArray().Any(s =>
                        s.ValueKind == JsonValueKind.Object
                        && s.TryGetProperty("codec_type", out var type)
                        && type.ValueKind == JsonValueKind.String
                        && type.GetString() == streamType);
        if (!holds)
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

        var packets = await ProbeAsync(
            ["-select_streams", $"{streamType[0]}:0", "-show_entries", "packet=pts_time", "-of", "csv=p=0", path], ct, limits);
        var times = packets.Output.Split('\n').Select(line => Parse(line.Trim().TrimEnd(','))).OfType<double>().ToList();
        return times.Count > 0 ? times.Max() : null;
    }

    public static double? Parse(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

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

    // The last argument is the output, whose own options come before it.
    public Task<ToolProcess.Run> FfmpegAsync(IReadOnlyList<string> arguments, CancellationToken ct) =>
        ToolProcess.RunAsync(ffmpeg,
        [
            "-v", "error", "-nostdin", "-y", "-filter_threads", _threads, "-threads", _threads,
            .. arguments.SkipLast(1), "-threads", _threads, arguments[^1]
        ], ct);
}