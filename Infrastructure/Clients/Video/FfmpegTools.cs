using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Infrastructure.Clients.Video;

// The two tools a video or a recording is read and made with, run as processes of the host's image.
// Every input is read through the demuxers its kind is recorded in alone and from a local file alone,
// so a file shaped as a playlist or a concat list cannot make ffmpeg read anything but the file itself.
// The input is always a file the caller wrote, never somebody's path.
public sealed class FfmpegTools(string ffmpeg = "ffmpeg", string ffprobe = "ffprobe")
{
    // What phones and browsers record video in: QuickTime/MP4 and Matroska/WebM.
    public static readonly string[] InputLimits =
        ["-format_whitelist", "mov,matroska", "-protocol_whitelist", "file"];

    // What recorders, phones and messengers write sound in: MP3, MP4/M4A, ADTS AAC, WAV, Ogg, FLAC.
    public static readonly string[] AudioInputLimits =
        ["-format_whitelist", "mp3,mov,aac,wav,ogg,flac", "-protocol_whitelist", "file"];

    public sealed record Run(int ExitCode, string Output, string Error);

    public Task<Run> ProbeAsync(IEnumerable<string> arguments, CancellationToken ct, IReadOnlyList<string>? limits = null) =>
        RunAsync(ffprobe, ["-v", "error", .. limits ?? InputLimits, .. arguments], ct);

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

    public Task<Run> FfmpegAsync(IEnumerable<string> arguments, CancellationToken ct) =>
        RunAsync(ffmpeg, ["-v", "error", "-nostdin", "-y", .. arguments], ct);

    private static async Task<Run> RunAsync(string tool, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var start = new ProcessStartInfo(tool)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        arguments.ToList().ForEach(start.ArgumentList.Add);

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new VideoToolsUnavailableException($"{tool} did not start");
        }
        catch (Win32Exception e)
        {
            throw new VideoToolsUnavailableException($"{tool} could not be started: {e.Message}", e);
        }

        // The time a run may take is the whole video's, which the caller's token carries.
        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var error = process.StandardError.ReadToEndAsync(ct);
            try
            {
                await process.WaitForExitAsync(ct);
                return new Run(process.ExitCode, await output, await error);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw;
            }
        }
    }
}

// The host cannot read videos or recordings at all just now: the tools are missing from its image.
// Not the file's fault, so not said as a refusal of it.
public sealed class VideoToolsUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);