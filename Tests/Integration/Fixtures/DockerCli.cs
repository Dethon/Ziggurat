using System.Diagnostics;

namespace Tests.Integration.Fixtures;

internal static class DockerCli
{
    // Shelling out instead of using testcontainers' ImageFromDockerfileBuilder: that builder posts to
    // the legacy /build endpoint, which rejects a Dockerfile's `COPY --chmod` ("the --chmod option
    // requires BuildKit"), so lemonade's build always failed and its suites skipped for a reason that read
    // like a missing image. The CLI builds with BuildKit, the same way the compose stack builds it.
    public static async Task<(int Exit, string StdErr)> RunAsync(TimeSpan timeout, params string[] args)
    {
        var psi = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi)!;
        // Read both pipes before waiting: a build fills them well past the OS buffer, and a full pipe
        // blocks the child forever.
        var stdOut = process.StandardOutput.ReadToEndAsync();
        var stdErr = process.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(true);
            throw new TimeoutException($"docker {args[0]} timed out after {timeout}");
        }

        await stdOut;
        return (process.ExitCode, await stdErr);
    }

    public static string Tail(string output) =>
        output.Length <= 400 ? output.Trim() : output[^400..].Trim();
}