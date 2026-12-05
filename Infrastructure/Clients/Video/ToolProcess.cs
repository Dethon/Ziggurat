using System.ComponentModel;
using System.Diagnostics;

namespace Infrastructure.Clients.Video;

// A tool of the host's image run on a file the caller wrote: ffmpeg and ffprobe for a video or a
// recording, qpdf for a PDF. Its arguments are a list, never a shell line, so nothing in a file's name
// or contents is ever read as one.
public static class ToolProcess
{
    public sealed record Run(int ExitCode, string Output, string Error);

    public static async Task<Run> RunAsync(string tool, IReadOnlyList<string> arguments, CancellationToken ct)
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
            process = Process.Start(start) ?? throw new ReadToolsUnavailableException($"{tool} did not start");
        }
        catch (Win32Exception e)
        {
            throw new ReadToolsUnavailableException($"{tool} could not be started: {e.Message}", e);
        }

        // The time a run may take is the whole read's, which the caller's token carries.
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
                TryKill(process);
                throw;
            }
        }
    }

    // The cancellation is the answer: a kill that fails — part of the tree left standing, a process gone in
    // between on a runtime that says so — must not replace it.
    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException)
        {
            // Already gone, or past reach: either way nothing is left running for this read.
        }
    }
}

// The host cannot read a video, a recording or a PDF at all just now: the tool is missing from its
// image. Not the file's fault, so not said as a refusal of it.
public sealed class ReadToolsUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);