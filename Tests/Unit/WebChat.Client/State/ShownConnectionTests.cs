using Microsoft.Extensions.Time.Testing;
using Shouldly;
using WebChat.Client.State;
using WebChat.Client.State.Connection;

namespace Tests.Unit.WebChat.Client.State;

public class ShownConnectionTests : IDisposable
{
    private readonly Dispatcher _dispatcher = new();
    private readonly FakeTimeProvider _time = new();
    private readonly ConnectionStore _store;
    private readonly ShownConnection _shown;
    private readonly List<ShownConnectionStatus> _seen = [];
    private readonly IDisposable _subscription;

    public ShownConnectionTests()
    {
        _store = new ConnectionStore(_dispatcher);
        _shown = new ShownConnection(_store, _time);
        _subscription = _shown.Status.Subscribe(_seen.Add);
    }

    public void Dispose()
    {
        _subscription.Dispose();
        _shown.Dispose();
        _store.Dispose();
    }

    [Fact]
    public void AStartingPage_ShowsConnecting_NotDisconnected()
    {
        _dispatcher.Dispatch(new ConnectionConnecting());

        _shown.Current.ShouldBe(ShownConnectionStatus.Connecting);
        _seen.ShouldBe([ShownConnectionStatus.Connecting]);
    }

    [Fact]
    public void AStartThatOutlastsTheGrace_ShowsWhatTheConnectionIsDoing()
    {
        _dispatcher.Dispatch(new ConnectionConnecting());

        _time.Advance(ShownConnection.Grace);

        _shown.Current.ShouldBe(ShownConnectionStatus.Reconnecting);
    }

    [Fact]
    public void Connected_ShowsAtOnce()
    {
        _dispatcher.Dispatch(new ConnectionConnecting());
        _dispatcher.Dispatch(new ConnectionConnected());

        _shown.Current.ShouldBe(ShownConnectionStatus.Connected);
    }

    [Fact]
    public void ABlipShorterThanTheGrace_IsNeverShown()
    {
        _dispatcher.Dispatch(new ConnectionConnected());

        _dispatcher.Dispatch(new ConnectionClosed());
        _dispatcher.Dispatch(new ConnectionConnecting());
        _time.Advance(ShownConnection.Grace - TimeSpan.FromMilliseconds(1));
        _dispatcher.Dispatch(new ConnectionConnected());
        _time.Advance(ShownConnection.Grace);

        _seen.ShouldBe([ShownConnectionStatus.Connecting, ShownConnectionStatus.Connected]);
    }

    [Fact]
    public void AnInterruptionThatOutlastsTheGrace_IsShown_AndFollowsTheConnectionFromThere()
    {
        _dispatcher.Dispatch(new ConnectionConnected());

        _dispatcher.Dispatch(new ConnectionReconnecting());
        _time.Advance(ShownConnection.Grace);
        _shown.Current.ShouldBe(ShownConnectionStatus.Reconnecting);

        _dispatcher.Dispatch(new ConnectionClosed());
        _shown.Current.ShouldBe(ShownConnectionStatus.Disconnected);

        _dispatcher.Dispatch(new ConnectionConnecting());
        _shown.Current.ShouldBe(ShownConnectionStatus.Reconnecting);

        _dispatcher.Dispatch(new ConnectionConnected());
        _shown.Current.ShouldBe(ShownConnectionStatus.Connected);
    }

    [Fact]
    public void TheGraceRunsFromTheInterruption_NotFromItsLatestStep()
    {
        _dispatcher.Dispatch(new ConnectionConnected());

        _dispatcher.Dispatch(new ConnectionClosed());
        _time.Advance(ShownConnection.Grace / 2);
        _dispatcher.Dispatch(new ConnectionConnecting());
        _time.Advance(ShownConnection.Grace / 2);

        _shown.Current.ShouldBe(ShownConnectionStatus.Reconnecting);
    }

    [Fact]
    public void ASecondBlip_GetsAGraceOfItsOwn()
    {
        _dispatcher.Dispatch(new ConnectionConnected());
        _dispatcher.Dispatch(new ConnectionClosed());
        _time.Advance(ShownConnection.Grace / 2);
        _dispatcher.Dispatch(new ConnectionConnected());

        _dispatcher.Dispatch(new ConnectionClosed());
        _time.Advance(ShownConnection.Grace - TimeSpan.FromMilliseconds(1));

        _shown.Current.ShouldBe(ShownConnectionStatus.Connected);
    }
}