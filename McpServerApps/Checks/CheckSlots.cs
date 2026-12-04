using McpServerApps.Settings;

namespace McpServerApps.Checks;

// The checks' concurrency limits (Checks:PerHousehold, Checks:Total). A check past a limit waits for a slot
// within its deadline and only then is refused, naming the limit that kept it out.
internal sealed class CheckSlots(AppsSettings settings, TimeProvider clock)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _byHousehold = new(StringComparer.Ordinal);
    private int _running;

    // Each woken to look again whenever a slot is let go.
    private readonly List<TaskCompletionSource> _waiting = [];

    public int Running
    {
        get
        {
            lock (_gate)
            {
                return _running;
            }
        }
    }

    public int Waiting
    {
        get
        {
            lock (_gate)
            {
                return _waiting.Count;
            }
        }
    }

    public async Task<CheckOutcome.Refused?> AdmitAsync(string household, TimeSpan remaining, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(remaining, clock);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        while (true)
        {
            TaskCompletionSource woken;
            CheckOutcome.Refused full;
            lock (_gate)
            {
                if (TryTake(household) is not { } kept)
                {
                    return null;
                }

                full = kept;
                woken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiting.Add(woken);
            }

            try
            {
                await woken.Task.WaitAsync(waiting.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return full;
            }
            finally
            {
                lock (_gate)
                {
                    _waiting.Remove(woken);
                }
            }
        }
    }

    // Under the gate: takes a slot, or names the limit that is full.
    private CheckOutcome.Refused? TryTake(string household)
    {
        var limits = settings.Checks;
        var mine = _byHousehold.GetValueOrDefault(household);
        if (mine >= limits.PerHousehold)
        {
            return new CheckOutcome.Refused("concurrent checks per household", limits.PerHousehold);
        }

        if (_running >= limits.Total)
        {
            return new CheckOutcome.Refused("concurrent checks on this server", limits.Total);
        }

        _byHousehold[household] = mine + 1;
        _running++;
        return null;
    }

    public void Release(string household)
    {
        lock (_gate)
        {
            _running--;
            if (--_byHousehold[household] == 0)
            {
                _byHousehold.Remove(household);
            }

            _waiting.ForEach(waiter => waiter.TrySetResult());
        }
    }
}