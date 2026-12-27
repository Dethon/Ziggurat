using Domain.Alerts;
using Domain.Contracts;
using Domain.DTOs.Channel;

namespace Infrastructure.Timers;

// In memory, as the timers it rings are: an agent that restarts has no offer left open to stop, and is handed
// what still rings by the server that raised it (ChannelAlerts).
public sealed class RingingAlerts(TimeProvider time) : IRingingAlerts
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (ChannelAlertNotification Alert, CancellationTokenSource Stopped)> _ringing = [];

    // The alerts that are over, and since when: for as long as one can ring, a copy of it may still be on its way.
    private readonly Dictionary<string, long> _over = [];

    public CancellationToken? Begin(ChannelAlertNotification alert)
    {
        lock (_gate)
        {
            if (_ringing.ContainsKey(alert.AlertId))
            {
                return null;
            }

            if (_over.ContainsKey(alert.AlertId))
            {
                return new CancellationToken(canceled: true);
            }

            var stopped = new CancellationTokenSource();
            _ringing[alert.AlertId] = (alert, stopped);
            return stopped.Token;
        }
    }

    public Task StopAsync(string alertId)
    {
        lock (_gate)
        {
            Over(alertId);
            return _ringing.TryGetValue(alertId, out var ringing) ? ringing.Stopped.CancelAsync() : Task.CompletedTask;
        }
    }

    public async Task<IReadOnlyList<ChannelAlertNotification>> StopAllAsync(Func<ChannelAlertNotification, bool> which)
    {
        IReadOnlyList<ChannelAlertNotification> stopping;
        lock (_gate)
        {
            stopping = [.. _ringing.Values.Select(ringing => ringing.Alert)
                .Where(alert => which(alert) && !_over.ContainsKey(alert.AlertId))];
        }

        await Task.WhenAll(stopping.Select(alert => StopAsync(alert.AlertId)));
        return stopping;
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