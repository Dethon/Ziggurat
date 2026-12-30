using McpServerApps.Store;

namespace McpServerApps.Checks;

// A check's own folder under its app's checks directory, published whole as `latest` of the files it checked once it
// ends. Checks of one app may run at once (Checks:PerHousehold), so a sweep spares every folder a running check holds,
// and sweeping and publishing take turns.
internal sealed class CheckRuns
{
    private readonly Lock _gate = new();
    private readonly HashSet<string> _running = [];

    public CheckRun Begin(string checks)
    {
        lock (_gate)
        {
            Sweep(checks);
            var run = new CheckRun(Path.Combine(checks, $"run-{Guid.NewGuid():N}"), End);
            Directory.CreateDirectory(run.Path);
            _running.Add(run.Path);
            return run;
        }
    }

    // What a crashed or stopped check left half done.
    private void Sweep(string checks)
    {
        if (!Directory.Exists(checks))
        {
            return;
        }

        foreach (var stale in Directory.EnumerateDirectories(checks)
                     .Where(d => Path.GetFileName(d) is var name && (name.StartsWith("run-") || name.StartsWith("retired-")))
                     .Where(d => !_running.Contains(d)))
        {
            Directory.Delete(stale, recursive: true);
        }
    }

    public void Discard(CheckRun run) => Directory.Delete(run.Path, recursive: true);

    public void Publish(string checks, CheckRun run) => Replace(checks, run.Path);

    // What the last check of files that were just published saw is what it saw of the ones they became.
    public void HandOver(WorkingFiles from, WorkingFiles to)
    {
        if (Directory.Exists(from.LatestCheck))
        {
            Replace(to.ChecksDirectory, from.LatestCheck);
        }
    }

    // Whole: the last run's files never mix with this one's.
    private void Replace(string checks, string with)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(checks);
            var latest = Path.Combine(checks, AppChecks.LatestDirectory);
            var retired = Path.Combine(checks, $"retired-{Guid.NewGuid():N}");
            if (Directory.Exists(latest))
            {
                Directory.Move(latest, retired);
            }

            Directory.Move(with, latest);
            if (Directory.Exists(retired))
            {
                Directory.Delete(retired, recursive: true);
            }
        }
    }

    // Whatever the check left of its folder is the next sweep's.
    private void End(CheckRun run)
    {
        lock (_gate)
        {
            _running.Remove(run.Path);
        }
    }
}

internal sealed class CheckRun(string path, Action<CheckRun> end) : IDisposable
{
    public string Path { get; } = path;

    public void Dispose() => end(this);
}