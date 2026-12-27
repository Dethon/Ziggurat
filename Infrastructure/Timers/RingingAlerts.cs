using Domain.Alerts;
using Domain.Contracts;

namespace Infrastructure.Timers;

// In memory, as the timers it rings are: an agent that restarts has no offer left open to stop, and is handed
// what still rings by the server that raised it (ChannelAlerts).
public sealed class RingingAlerts(TimeProvider time) : IRingingAlerts
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, CancellationTokenSource> _ringing = [];

    // The alerts that are over, and since when: for as long as one can ring, a copy of it may still be on its way.
    private readonly Dictionary<string, long> _over = [];

    public CancellationToken? Begin(string alertId)
    {
        lock (_gate)
        {
            if (_ringing.ContainsKey(alertId))
            {
                return null;
            }

            if (_over.ContainsKey(alertId))
            {
                return new CancellationToken(canceled: true);
            }

            return (_ringing[alertId] = new CancellationTokenSource()).Token;
        }
    }

    public Task StopAsync(string alertId)
    {
        CancellationTokenSource? stopped;
        lock (_gate)
        {
            Over(alertId);
            stopped = _ringing.GetValueOrDefault(alertId);
        }

        return stopped?.CancelAsync() ?? Task.CompletedTask;
    }

    public bool Remembers(string alertId)
    {
        lock (_gate)
        {
            return _over.ContainsKey(alertId);
        }
    }

    public void End(string alertId)
    {
        lock (_gate)
        {
            Over(alertId);
            _ringing.Remove(alertId);
        }
    }

    private void Over(string alertId)
    {
        foreach (var (old, _) in _over.Where(entry => time.GetElapsedTime(entry.Value) >= RingPlan.Longest).ToList())
        {
            _over.Remove(old);
        }

        _over[alertId] = time.GetTimestamp();
    }
}