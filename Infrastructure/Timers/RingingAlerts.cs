using System.Collections.Concurrent;
using Domain.Contracts;

namespace Infrastructure.Timers;

// In memory, as the timers it rings are: an agent that restarts has no offer left open to stop, and is handed
// what still rings by the server that raised it (ChannelAlerts).
public sealed class RingingAlerts(TimeProvider time) : IRingingAlerts
{
    // Far longer than an alert takes to come after its own stop. Every alert dismissed on a satellite is stopped here
    // and few of them ring here too, so none is kept for good.
    public static readonly TimeSpan StopRemembered = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, long> _stoppedFirst = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _ringing = new();

    public CancellationToken? Begin(string alertId)
    {
        if (_stoppedFirst.TryRemove(alertId, out _))
        {
            return new CancellationToken(canceled: true);
        }

        var stopped = new CancellationTokenSource();
        if (_ringing.TryAdd(alertId, stopped))
        {
            return stopped.Token;
        }

        stopped.Dispose();
        return null;
    }

    public async Task StopAsync(string alertId)
    {
        foreach (var (old, _) in _stoppedFirst.Where(entry => time.GetElapsedTime(entry.Value) >= StopRemembered))
        {
            _stoppedFirst.TryRemove(old, out _);
        }

        if (!_ringing.TryGetValue(alertId, out var stopped))
        {
            _stoppedFirst[alertId] = time.GetTimestamp();
            return;
        }

        try
        {
            await stopped.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // It ended between being found and being stopped.
        }
    }

    public bool Remembers(string alertId) => _stoppedFirst.ContainsKey(alertId);

    public void End(string alertId)
    {
        if (_ringing.TryRemove(alertId, out var stopped))
        {
            stopped.Dispose();
        }
    }
}