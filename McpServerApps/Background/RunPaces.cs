namespace McpServerApps.Background;

// How long each person's run of each app waits for its next: the app's own interval, until its script keeps
// running out of time. Each is the whole limit of the one runner there is, so from the second in a row the
// wait doubles, to a day at most (or its own interval, where that is longer).
//
// - **One that lost time to a call with no answer counts for nothing** (ScriptEnd.Stalled): what it asked was
//   not answering, and an outage must not leave its alerts slow once it is over.
// - Ending as it should clears it, and another served commit is another script. Any other end is no sign that
//   it got any faster.
//
// Kept in memory, as when runs are due is (BackgroundPoller): a restart gives each its own interval back.
internal sealed class RunPaces
{
    private static readonly TimeSpan _most = TimeSpan.FromDays(1);

    // More than any interval takes to reach that.
    private const int MostDoublings = 12;

    private readonly Dictionary<RunSubject, (string? Commit, int InARow)> _outOfTime = [];

    public void Ended(RunSubject subject, string? commit, ScriptEnd end)
    {
        switch (end)
        {
            case { Outcome: ScriptEnd.Done }:
                _outOfTime.Remove(subject);
                break;
            case { Outcome: ScriptEnd.Deadline, Stalled: false }:
                _outOfTime[subject] = (commit, InARow(subject, commit) + 1);
                break;
        }
    }

    public TimeSpan WaitOf(RunSubject subject, string? commit, TimeSpan every)
    {
        var doublings = Math.Clamp(InARow(subject, commit) - 1, 0, MostDoublings);
        var wait = every * Math.Pow(2, doublings);
        var most = every > _most ? every : _most;
        return wait < most ? wait : most;
    }

    public void Forget(Func<RunSubject, bool> gone) => _outOfTime.Keys.Where(gone).ToList().ForEach(subject => _outOfTime.Remove(subject));

    private int InARow(RunSubject subject, string? commit) =>
        _outOfTime.TryGetValue(subject, out var kept) && kept.Commit == commit ? kept.InARow : 0;
}