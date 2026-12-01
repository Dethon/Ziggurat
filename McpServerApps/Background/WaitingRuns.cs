using Domain.DTOs.Channel;
using McpServerApps.Store;

namespace McpServerApps.Background;

// Whose run: one app's script, as one person.
internal readonly record struct RunSubject(string Household, string App, Account Person);

// A run that came due and has not been made, since when, and how long is waited between two of it.
internal sealed record WaitingRun(RunSubject Subject, BuiltApp App, DateTimeOffset Due, TimeSpan Wait);

// The runs that are due, in the order they are made. **Households share the runner's time, not its turns**: the
// next is of the one that has used the least, so a slow script mostly delays its own household; turns decide
// where they have used the same, and within one the run waiting longest goes first. Each subject waits once,
// however many of its times go by.
//
// - **Nobody saves time up, nor owes more than their own last run's**: one that had nothing waiting starts level
//   with those that have, so it cannot hold the runner until it has caught up, or after them by what is left of
//   what its last run took more. One not seen before goes after at most one more run of another's.
// - What is used while nobody waits costs nobody anything, so once nothing is waiting all are level again. **That
//   is known only once what came due during the last run has been looked for** (Looked).
internal sealed class WaitingRuns
{
    private readonly List<WaitingRun> _waiting = [];
    private readonly Dictionary<string, TimeSpan> _used = [];
    private readonly Dictionary<string, long> _lastRan = [];
    private long _ran;

    // What the household whose run was last made had used as it was chosen, the least of any: where one with
    // nothing more kept for it starts.
    private TimeSpan _level;

    public WaitingRun? Next => _waiting
        .OrderBy(run => UsedBy(run.Subject.Household))
        .ThenBy(run => _lastRan.GetValueOrDefault(run.Subject.Household))
        .ThenBy(run => run.Due)
        .FirstOrDefault();

    public void Add(WaitingRun run)
    {
        if (_waiting.All(waiting => waiting.Subject != run.Subject))
        {
            _waiting.Add(run);
        }
    }

    // Held: how long it had the runner, however it went.
    public void Ran(WaitingRun run, TimeSpan held)
    {
        var household = run.Subject.Household;
        _waiting.Remove(run);
        _lastRan[household] = ++_ran;
        _level = UsedBy(household);
        _used[household] = _level + held;
    }

    // All that is due by now has been added.
    public void Looked()
    {
        if (_waiting.Count == 0)
        {
            _used.Clear();
        }
    }

    private TimeSpan UsedBy(string household) =>
        _used.TryGetValue(household, out var used) && used > _level ? used : _level;

    public void Forget(Func<RunSubject, bool> gone) => _waiting.RemoveAll(run => gone(run.Subject));
}