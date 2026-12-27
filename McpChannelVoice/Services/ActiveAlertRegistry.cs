using Domain.DTOs.Voice;

namespace McpChannelVoice.Services;

public sealed class AlertHandle
{
    private readonly CancellationTokenSource _cts;
    private int _rounds;

    public AlertHandle(
        CancellationTokenSource cts, IReadOnlyList<string> satelliteIds, string text, AnnounceKind kind,
        IReadOnlyList<string>? alertIds = null)
    {
        ArgumentNullException.ThrowIfNull(cts);
        ArgumentNullException.ThrowIfNull(satelliteIds);
        ArgumentNullException.ThrowIfNull(text);
        _cts = cts;
        SatelliteIds = satelliteIds;
        Text = text;
        Kind = kind;
        AlertIds = alertIds ?? [];
    }

    public IReadOnlyList<string> SatelliteIds { get; }
    public string Text { get; }
    public AnnounceKind Kind { get; }

    // What it rings under on its people's channels, when it may ring there too.
    public IReadOnlyList<string> AlertIds { get; }
    public CancellationToken Token => _cts.Token;
    public bool IsAcknowledged { get; private set; }

    // How many rounds have gone out so far.
    public int Rounds => Volatile.Read(ref _rounds);

    public void CountRound() => Interlocked.Increment(ref _rounds);

    // It was dismissed on one of those channels, which the agent has told the others.
    public bool OnAChannel { get; private set; }

    public void Acknowledge(bool onAChannel = false)
    {
        OnAChannel = onAChannel;
        IsAcknowledged = true;
        _cts.Cancel();
    }
}

// Maps each targeted satellite id to EVERY alert covering it. Acknowledging a satellite cancels all
// of its active alerts (one wake dismisses everything ringing there — the Alexa "stop" model); each
// alert's shared CTS also stops it on its sibling satellites. Returns what was dismissed so the
// caller can hand the descriptions to the snooze context flow. DismissAll is the agent-reachable
// variant (exec ./dismiss on /timers): everything ringing anywhere, from any room or channel.
public sealed class ActiveAlertRegistry
{
    private readonly Dictionary<string, List<AlertHandle>> _bySatellite = new();
    private readonly Lock _gate = new();

    public void Register(AlertHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        lock (_gate)
        {
            foreach (var id in handle.SatelliteIds)
            {
                if (!_bySatellite.TryGetValue(id, out var handles))
                {
                    handles = [];
                    _bySatellite[id] = handles;
                }
                handles.Add(handle);
            }
        }
    }

    public IReadOnlyList<DismissedAlert> Acknowledge(string satelliteId)
    {
        List<AlertHandle> acknowledged;
        lock (_gate)
        {
            if (!_bySatellite.TryGetValue(satelliteId, out var handles))
            {
                return [];
            }
            acknowledged = handles.ToList();
        }

        // Acknowledge/Discard outside the lock: Acknowledge cancels a CTS whose continuations may
        // re-enter the registry (Discard from the alert loop's finally).
        foreach (var handle in acknowledged)
        {
            handle.Acknowledge();
            Discard(handle);
        }
        return acknowledged.Select(h => new DismissedAlert(h.Text, h.Kind)).ToList();
    }

    public IReadOnlyList<DismissedAlert> DismissAll() => Dismiss(_ => true, onAChannel: false);

    // Its person dismissed it where it also rang: on their chat client or Telegram.
    public void DismissedOnAChannel(string alertId) => Dismiss(handle => handle.AlertIds.Contains(alertId), onAChannel: true);

    private List<DismissedAlert> Dismiss(Func<AlertHandle, bool> which, bool onAChannel)
    {
        List<AlertHandle> all;
        lock (_gate)
        {
            all = _bySatellite.Values.SelectMany(h => h).Distinct().Where(which).ToList();
        }

        // Acknowledge/Discard outside the lock, same re-entrancy reason as Acknowledge above.
        foreach (var handle in all)
        {
            handle.Acknowledge(onAChannel);
            Discard(handle);
        }
        return all.Select(h => new DismissedAlert(h.Text, h.Kind)).ToList();
    }

    // How many alerts still cover a satellite. The insistent loop asks after discarding its own
    // handle, so zero means nothing else is ringing there and the alert hold can be released.
    public int CountFor(string satelliteId)
    {
        lock (_gate)
        {
            return _bySatellite.TryGetValue(satelliteId, out var handles) ? handles.Count : 0;
        }
    }

    public void Discard(AlertHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        lock (_gate)
        {
            foreach (var id in handle.SatelliteIds)
            {
                if (!_bySatellite.TryGetValue(id, out var handles))
                {
                    continue;
                }
                handles.Remove(handle);
                if (handles.Count == 0)
                {
                    _bySatellite.Remove(id);
                }
            }
        }
    }
}