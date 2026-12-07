using System.Reactive.Linq;
using System.Reactive.Subjects;

namespace WebChat.Client.State.Connection;

public enum ShownConnectionStatus
{
    Connecting,
    Connected,
    Reconnecting,
    Disconnected
}

public static class ShownConnectionWords
{
    public static string Label(this ShownConnectionStatus status) => status switch
    {
        ShownConnectionStatus.Connected => "Connected",
        ShownConnectionStatus.Connecting => "Connecting...",
        ShownConnectionStatus.Reconnecting => "Reconnecting...",
        _ => "Disconnected"
    };

    public static string CssClass(this ShownConnectionStatus status) => status switch
    {
        ShownConnectionStatus.Connected => "connected",
        ShownConnectionStatus.Connecting => "connecting",
        ShownConnectionStatus.Reconnecting => "reconnecting",
        _ => ""
    };
}

// What the page says about its connection, which is not what the connection is doing: most
// interruptions are a rebuild over in a couple of seconds, and a phone resuming the installed app
// starts every visit with one. Saying each of them made a working app look broken, so an
// interruption is said only once it has outlasted the grace; until then the page keeps showing what
// it showed. Becoming live is said at once. Everything that draws the connection reads this, so
// the header, the dot and the banner cannot disagree.
public sealed class ShownConnection : IDisposable
{
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(4);

    private readonly BehaviorSubject<ShownConnectionStatus> _status = new(ShownConnectionStatus.Connecting);
    private readonly TimeProvider _timeProvider;
    private readonly IDisposable _subscription;
    private readonly Lock _gate = new();
    private ConnectionStatus _actual = ConnectionStatus.Disconnected;
    private ITimer? _grace;
    private bool _outlasted;

    public ShownConnection(ConnectionStore store, TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
        _subscription = store.StateObservable
            .Select(state => state.Status)
            .DistinctUntilChanged()
            .Subscribe(Follow);
    }

    public ShownConnectionStatus Current => _status.Value;

    public IObservable<ShownConnectionStatus> Status => _status.DistinctUntilChanged();

    public void Dispose()
    {
        _subscription.Dispose();
        lock (_gate)
        {
            _grace?.Dispose();
            _grace = null;
        }

        _status.Dispose();
    }

    private void Follow(ConnectionStatus actual)
    {
        lock (_gate)
        {
            _actual = actual;
            if (actual == ConnectionStatus.Connected)
            {
                _grace?.Dispose();
                _grace = null;
                _outlasted = false;
            }
            else if (!_outlasted)
            {
                // One grace an interruption, run from its start: the steps of a rebuild
                // (closed, connecting, closed again) must not each restart it.
                _grace ??= _timeProvider.CreateTimer(
                    _ => Outlast(), null, Grace, Timeout.InfiniteTimeSpan);
                return;
            }
        }

        Show();
    }

    private void Outlast()
    {
        lock (_gate)
        {
            if (_grace is null)
            {
                return;
            }

            _grace.Dispose();
            _grace = null;
            _outlasted = true;
        }

        Show();
    }

    private void Show()
    {
        ShownConnectionStatus shown;
        lock (_gate)
        {
            shown = _actual switch
            {
                ConnectionStatus.Connected => ShownConnectionStatus.Connected,
                ConnectionStatus.Disconnected => ShownConnectionStatus.Disconnected,
                _ => ShownConnectionStatus.Reconnecting
            };
        }

        _status.OnNext(shown);
    }
}