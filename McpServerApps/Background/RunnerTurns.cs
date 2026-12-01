namespace McpServerApps.Background;

// Whose turn it is with the apps runner, which takes one script at a time: whoever runs one holds a turn
// for it. Somebody is waiting on a check, so its runs go ahead of every one of the timer's that is waiting,
// each kind in the order it asked; a turn that is held is never taken away.
public sealed class RunnerTurns
{
    private readonly Lock _gate = new();
    private readonly LinkedList<TaskCompletionSource> _checks = new();
    private readonly LinkedList<TaskCompletionSource> _timer = new();
    private bool _held;

    internal int Waiting
    {
        get
        {
            lock (_gate)
            {
                return _checks.Count + _timer.Count;
            }
        }
    }

    public Task<IDisposable> ForACheckAsync(CancellationToken ct) => TakeAsync(_checks, ct);

    public Task<IDisposable> ForTheTimerAsync(CancellationToken ct) => TakeAsync(_timer, ct);

    private async Task<IDisposable> TakeAsync(LinkedList<TaskCompletionSource> line, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        LinkedListNode<TaskCompletionSource> mine;
        lock (_gate)
        {
            if (!_held)
            {
                _held = true;
                return new Turn(this);
            }

            mine = line.AddLast(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }

        try
        {
            await mine.Value.Task.WaitAsync(ct);
            return new Turn(this);
        }
        catch (OperationCanceledException)
        {
            GiveUp(mine);
            throw;
        }
    }

    // Out of line; or, where the turn came just as it was given up, on to whoever is next.
    private void GiveUp(LinkedListNode<TaskCompletionSource> mine)
    {
        lock (_gate)
        {
            if (mine.List is { } line)
            {
                line.Remove(mine);
                return;
            }
        }

        Pass();
    }

    private void Pass()
    {
        lock (_gate)
        {
            if ((_checks.First ?? _timer.First) is not { } next)
            {
                _held = false;
                return;
            }

            next.List!.Remove(next);
            next.Value.SetResult();
        }
    }

    private sealed class Turn(RunnerTurns turns) : IDisposable
    {
        private int _passed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _passed, 1) == 0)
            {
                turns.Pass();
            }
        }
    }
}