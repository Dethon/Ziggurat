using Domain.Tools.Web.Vfs;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace McpServerWebSearch.Services;

// Removes each conversation's browser files once nobody has written there for the keep time: at start,
// for what a stopped server left, and every hour after.
public sealed class WebFileSweep(
    WebFileAreas areas,
    TimeSpan keep,
    TimeProvider time,
    ILogger<WebFileSweep> logger) : BackgroundService
{
    private static readonly TimeSpan _every = TimeSpan.FromHours(1);

    // Made here, not in ExecuteAsync: a timer made on the pool thread can miss a fake clock's advance.
    private readonly PeriodicTimer _timer = new(_every, time);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            do
            {
                Sweep();
            } while (await _timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException)
        {
            // Host shutting down.
        }
    }

    private void Sweep()
    {
        try
        {
            if (areas.Sweep(keep, time.GetUtcNow()) is > 0 and var removed)
            {
                logger.LogInformation("Removed the browser files of {Count} conversations nobody had written to", removed);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file held open or a directory gone under the walk: the next hour finds it.
            logger.LogWarning(ex, "The browser's files could not be swept");
        }
    }

    public override void Dispose()
    {
        _timer.Dispose();
        base.Dispose();
    }
}