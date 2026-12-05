using System.ComponentModel;
using System.Diagnostics;

namespace Infrastructure.Clients.Video;

// The two tools a video is read and made with, run as processes of the host's image. Every input is
// read through the demuxers phones and browsers record in alone (QuickTime/MP4 and Matroska/WebM) and
// from a local file alone, so a file shaped as a playlist or a concat list cannot make ffmpeg read
// anything but the video itself. The input is always a file the caller wrote, never somebody's path.
public sealed class FfmpegTools(string ffmpeg = "ffmpeg", string ffprobe = "ffprobe")
{
    public static readonly string[] InputLimits =
        ["-format_whitelist", "mov,matroska", "-protocol_whitelist", "file"];

    public sealed record Run(int ExitCode, string Output, string Error);

    public Task<Run> ProbeAsync(IEnumerable<string> arguments, CancellationToken ct) =>
        RunAsync(ffprobe, ["-v", "error", .. InputLimits, .. arguments], ct);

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

// The host cannot read videos at all just now: the tools are missing from its image, or reading one
// ran past its time. Not the video's fault, so not said as a refusal of it.
public sealed class VideoToolsUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);