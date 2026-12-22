using DotNet.Testcontainers.Containers;

namespace Tests.Integration.Fixtures;

// A fixture's container that would not start, said out loud. A fixture skips its tests for what the
// machine lacks (no Docker, models never provisioned); a container that has everything and still did not
// come up is a failure, and a fixture that skipped on it hid one: once in sixty runs the Lemonade
// container did not start, eight tests skipped, and the run was green with nothing to say why.
internal static class ContainerStart
{
    // Started within the limit, or thrown with what the container wrote before it gave up. The inner
    // exception is the start's own (Docker's refusal, the wait given up), for a caller that tells them apart.
    public static async Task StartOrSayWhyAsync(this IContainer container, string what, TimeSpan limit)
    {
        using var limited = new CancellationTokenSource(limit);
        try
        {
            await container.StartPatientlyAsync(limited.Token);
        }
        catch (Exception failure)
        {
            throw new ContainerStartFailure(
                $"the {what} container could not be started: {failure.Message}\n{await LogsOfAsync(container)}", failure);
        }
    }

    // A container that was never created has no log to read, and that is not what went wrong.
    private static async Task<string> LogsOfAsync(IContainer container)
    {
        try
        {
            var (stdout, stderr) = await container.GetLogsAsync();
            return $"--- its output ---\n{stdout}\n{stderr}";
        }
        catch (Exception)
        {
            return "(it left no output)";
        }
    }
}

internal sealed class ContainerStartFailure(string message, Exception inner) : InvalidOperationException(message, inner);