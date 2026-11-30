using Domain.DTOs.Channel;
using McpServerApps.Store;

namespace McpServerApps.Background;

// Whose run: one app's script, as one person.
internal readonly record struct RunSubject(string Household, string App, Account Person);

// A run that came due and has not been made, since when, and how often its app asks for one.
internal sealed record WaitingRun(RunSubject Subject, BuiltApp App, DateTimeOffset Due, TimeSpan Every);

// The runs that are due, in the order they are made: the household whose last run was longest ago first,
// and of its own the one waiting longest. So whatever one household has waiting, another's goes after at
// most one more of them. Each subject waits once, however many of its times go by.
internal sealed class WaitingRuns
{
    private readonly List<WaitingRun> _waiting = [];
    private readonly Dictionary<string, long> _lastRan = [];
    private long _ran;

    public WaitingRun? Next => _waiting
        .OrderBy(run => _lastRan.GetValueOrDefault(run.Subject.Household))
        .ThenBy(run => run.Due)
        .FirstOrDefault();

    public void Add(WaitingRun run)
    {
        if (_waiting.All(waiting => waiting.Subject != run.Subject))
        {
            _waiting.Add(run);
        }
    }

    public void Ran(WaitingRun run)
    {
        _waiting.Remove(run);
        _lastRan[run.Subject.Household] = ++_ran;
    }

    public void Forget(Func<RunSubject, bool> gone) => _waiting.RemoveAll(run => gone(run.Subject));
}