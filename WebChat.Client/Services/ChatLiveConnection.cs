using System.Net.Sockets;
using System.Net.WebSockets;
using Microsoft.AspNetCore.SignalR.Client;
using WebChat.Client.Contracts;
using WebChat.Client.State.Hub;

namespace WebChat.Client.Services;

public sealed class ChatLiveConnection(
    IHubConnectionFactory connectionFactory,
    IHubEventBinder eventBinder,
    ConnectionEventDispatcher connectionEventDispatcher,
    TimeProvider timeProvider) : IChatLiveConnection
{
    private static readonly TimeSpan _probeWait = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan _closedRetryDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan _firstRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _maxRetryDelay = TimeSpan.FromSeconds(30);

    private readonly ConnectionEventDispatcher _connectionEventDispatcher = connectionEventDispatcher;
    private readonly OverlappingAttempts _attempts = new(timeProvider);
    private readonly SemaphoreSlim _reconnectLock = new(1, 1);
    private readonly CancellationTokenSource _disposal = new();
    private BoundConnection? _held;
    private bool _disposed;
    private bool _refused;
    private int _keepingTrying;

    // The one place that decides whether a hub call can be made. A connection that is null,
    // still connecting or reconnecting cannot carry one — the last two are present and not
    // live, which is the window the old per-call null guards missed entirely. The transport
    // can also die between the state check and the answer, so the outcome of the call is part
    // of the same decision: a call the transport failed to carry answers not live too.
    private IChatHubConnection? LiveHubConnection =>
        _held is { Connection: { State: HubConnectionState.Connected } connection } ? connection : null;

    public async Task<HubResult<T>> InvokeAsync<T>(string methodName, params object?[] args)
    {
        if (LiveHubConnection is not { } connection)
        {
            return HubResult<T>.NotLive;
        }

        try
        {
            return await connection.InvokeAsync<T>(methodName, args);
        }
        catch (Exception exception) when (IsTransportFault(exception))
        {
            return HubResult<T>.NotLive;
        }
    }

    public async Task<HubResult<Nothing>> InvokeAsync(string methodName, params object?[] args)
    {
        if (LiveHubConnection is not { } connection)
        {
            return HubResult<Nothing>.NotLive;
        }

        try
        {
            return await connection.InvokeAsync(methodName, args);
        }
        catch (Exception exception) when (IsTransportFault(exception))
        {
            return HubResult<Nothing>.NotLive;
        }
    }

    public async Task<HubResult<IAsyncEnumerable<T>>> StreamAsync<T>(string methodName, params object?[] args)
    {
        if (LiveHubConnection is not { } connection)
        {
            return HubResult<IAsyncEnumerable<T>>.NotLive;
        }

        try
        {
            var opened = await connection.StreamAsync<T>(methodName, args);
            return opened.IsLive
                ? HubResult<IAsyncEnumerable<T>>.Answered(LostWhereTheTransportDies(opened.Value!))
                : opened;
        }
        catch (Exception exception) when (IsTransportFault(exception))
        {
            return HubResult<IAsyncEnumerable<T>>.NotLive;
        }
    }

    // The transport can die between two items as it can before the first: a phone's socket, while its
    // page was in the background. That is the wire going not live under a stream that was, not the
    // stream failing, and it is told as that (HubStreamLostException): raw, a reader drew the socket's
    // error as the reply's own. A cancellation is in the family as everywhere here — a clean close
    // leaves the reply just as unfinished.
    private static async IAsyncEnumerable<T> LostWhereTheTransportDies<T>(IAsyncEnumerable<T> stream)
    {
        await using var items = stream.GetAsyncEnumerator();
        while (true)
        {
            try
            {
                if (!await items.MoveNextAsync())
                {
                    yield break;
                }
            }
            catch (Exception exception) when (IsTransportFault(exception))
            {
                throw new HubStreamLostException(exception);
            }

            yield return items.Current;
        }
    }

    // The transport-fault family, named: an invocation in flight when the connection dies
    // faults with whatever closed it — a cancellation on a clean close, the socket, WebSocket
    // or IO error otherwise, an HTTP or timeout failure from the outer layers, and an
    // ObjectDisposedException from a connection torn down mid-call. These verbs carry no
    // caller token, so a cancellation surfacing here is never the caller's own. A call that
    // races the state check gets SignalR's own InvalidOperationException for it — that exact
    // message is the one signal that a live check just lost the race, so only that message (or
    // ObjectDisposedException, which derives from it) folds an InvalidOperationException into
    // this family. Anything else — a HubException, which is the server answering, or a
    // client-side serialization or argument bug — is not "not live": it propagates to the
    // caller's fault logging instead of raising a connectivity toast over a programming error.
    private static bool IsTransportFault(Exception exception) => exception switch
    {
        ObjectDisposedException => true,
        InvalidOperationException e => IsConnectionInactiveMessage(e.Message),
        OperationCanceledException or HttpRequestException or TimeoutException or IOException
            or SocketException or WebSocketException => true,
        _ => false
    };

    // SignalR's own wording for a call that reached the transport after it stopped being live:
    // "The '{methodName}' method cannot be called if the connection is not active".
    private static bool IsConnectionInactiveMessage(string message) =>
        message.Contains("connection is not active", StringComparison.OrdinalIgnoreCase);

    // An installed app opens on its cached client whatever the proxy would now say, so a refusal here
    // is announced like one on a reconnect, and still thrown to the caller as the failed connect it is.
    //
    // Under the reconnect lock, as a rebuild is: a caller waiting for the connection (EnsureLiveAsync)
    // then waits for this one, and a trigger leaves it alone, where either used to find it not yet
    // connected and tear it down to build another.
    public async Task ConnectAsync()
    {
        await _reconnectLock.WaitAsync();
        try
        {
            if (_held is null)
            {
                _connectionEventDispatcher.HandleConnecting();
                await HoldAsync(await FirstLiveAsync(failuresAllowed: 1, _disposal.Token));
            }
        }
        catch (Exception exception) when (HubRefusal.Is(exception))
        {
            _connectionEventDispatcher.HandleSessionRefused(HubRefusal.IsSignedOut(exception));
            throw;
        }
        catch
        {
            // Nothing else retries a first connect: the visibility and online triggers fire when a
            // page is backgrounded or the network drops, and a page opened while the hub restarts (a
            // deploy) has neither happen to it, so it would sit Disconnected until somebody reloaded.
            // The caller still sees this attempt fail; becoming live later is a new epoch, which is
            // where whatever the first connect was for gets done.
            _ = KeepTryingAsync();
            throw;
        }
        finally
        {
            _reconnectLock.Release();
        }
    }

    // Waits first, so the attempt that just failed is not repeated at once, and doubles up to a
    // ceiling, so a hub that stays down is asked about twice a minute rather than hammered. Ends once
    // live, refused (RebuildAsync has announced it) or disposed.
    // One loop at a time: a rebuild it starts that gives up again would otherwise start another.
    private async Task KeepTryingAsync()
    {
        if (Interlocked.Exchange(ref _keepingTrying, 1) == 1)
        {
            return;
        }

        try
        {
            var delay = _firstRetryDelay;
            while (!_disposed && !_refused && LiveHubConnection is null)
            {
                await Task.Delay(delay, timeProvider);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _maxRetryDelay.Ticks));
                await ReconnectIfNeededAsync();
            }
        }
        finally
        {
            Volatile.Write(ref _keepingTrying, 0);
        }
    }

    // The first of several to become live. An attempt on a line that is up fails at once; one that hangs, or
    // is only slow, gets others beside it.
    private Task<BoundConnection> FirstLiveAsync(int failuresAllowed, CancellationToken cancellationToken) =>
        _attempts.FirstAsync(StartBoundAsync, failuresAllowed, HubRefusal.Is, cancellationToken);

    private async Task<BoundConnection> StartBoundAsync(CancellationToken cancellationToken)
    {
        var connection = await connectionFactory.CreateAsync();

        // Bind before starting: a push that arrives immediately after the handshake would
        // otherwise land on a connection with no handlers. Binding here is also what makes a
        // rebuilt connection heard at all — the server pushes belong to the hub connection
        // instance, so a rebuild that skipped this step would leave the client connected and deaf.
        var bound = new BoundConnection(connection, eventBinder.Bind(connection));
        try
        {
            await connection.StartAsync(cancellationToken);
            return bound;
        }
        catch
        {
            await bound.DisposeAsync();
            throw;
        }
    }

    // The one place a connection becomes this page's. Its lifecycle is listened to from here on and not
    // before: what becomes of an attempt beside the one that was kept is nobody's news.
    private async Task HoldAsync(BoundConnection live)
    {
        // Disposed of while the attempt was under way (e.g. the circuit tore down mid-rebuild):
        // nothing is published into a dead store.
        if (_disposed)
        {
            await live.DisposeAsync();
            return;
        }

        _held = live;
        live.Connection.Closed += OnConnectionClosed;
        live.Connection.Reconnecting += OnConnectionReconnecting;
        live.Connection.Reconnected += OnConnectionReconnected;

        // Lost before anybody listened: no event will say so any more.
        if (LiveHubConnection is null)
        {
            await TearDownAsync();
            throw new IOException("The connection was lost as it started");
        }

        // Publishing Connected advances the connection epoch, which is what session recovery
        // and catch-up are keyed on. Neither runs on the first one.
        _connectionEventDispatcher.HandleConnected();
    }

    // A trigger — a resume, a close, connectivity returning — rather than a request. Another
    // reconnect already running is the work this one wanted done, so it leaves it to that one.
    public Task ReconnectIfNeededAsync() => ReconnectAsync(waitForOneInFlight: false);

    // Opening a file picker on a phone backgrounds the page, and one held open past the server's
    // client timeout kills the connection while the person is still choosing. Their file arrives
    // with the resume, racing the reconnect the resume itself triggered — so a caller carrying it
    // waits for that reconnect to finish rather than being told the connection is down by the very
    // rebuild that is about to bring it back. It goes through the same probe-or-rebuild as a
    // resume, which is also what settles the other half of a picker's cost: the connection this
    // caller is about to use may be a zombie that still reports Connected.
    public async Task<bool> EnsureLiveAsync()
    {
        await ReconnectAsync(waitForOneInFlight: true);
        return LiveHubConnection is not null;
    }

    public async Task RenewAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _reconnectLock.WaitAsync();
        try
        {
            if (!_disposed)
            {
                await RebuildAsync();
            }
        }
        finally
        {
            _reconnectLock.Release();
        }
    }

    private async Task ReconnectAsync(bool waitForOneInFlight)
    {
        if (_disposed)
        {
            return;
        }

        var waited = !await _reconnectLock.WaitAsync(0);
        if (waited)
        {
            if (!waitForOneInFlight)
            {
                return;
            }

            await _reconnectLock.WaitAsync();
        }

        try
        {
            // The connection waited for is live by the word of whoever just made it. Probed as well,
            // the ping queues behind everything a first load has asked (the hub answers a connection's
            // calls one at a time), and on a slow line outwaits its timeout and takes the new
            // connection down in the middle of them.
            if (_disposed || (waited && LiveHubConnection is not null))
            {
                return;
            }

            var action = ForegroundReconnectPolicy.Decide(_held?.Connection.State);
            await (action == ForegroundAction.Probe ? ProbeAsync(_held!.Connection) : RebuildAsync());
        }
        finally
        {
            _reconnectLock.Release();
        }
    }

    // A reported-Connected connection may be a post-background zombie: the transport is dead but no close
    // event fired, so SignalR still thinks it's up. It is asked before it is trusted. One that has not
    // answered yet may as well be healthy on a slow line, or busy with what the page asked before, so it is
    // kept while another is begun beside it, and whichever proves itself first is the one.
    private async Task ProbeAsync(IChatHubConnection connection)
    {
        var answering = AnswersAsync(connection);
        if (await EndsWithinAsync(answering, _probeWait))
        {
            if (!await answering)
            {
                await RebuildAsync();
            }

            return;
        }

        using var unneeded = CancellationTokenSource.CreateLinkedTokenSource(_disposal.Token);
        var replacing = FirstLiveAsync(OverlappingAttempts.Most, unneeded.Token);
        if (await Task.WhenAny(answering, replacing) == answering && await answering)
        {
            await unneeded.CancelAsync();
            _ = OverlappingAttempts.LetGoAsync(replacing);
            return;
        }

        await ReplaceAsync(replacing);
    }

    // Never faults: a transport failure, or a server without the Ping method, is a connection to replace. It
    // waits for as long as the connection lasts, which ends it.
    private static async Task<bool> AnswersAsync(IChatHubConnection connection)
    {
        try
        {
            return await connection.PingAsync(CancellationToken.None);
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> EndsWithinAsync(Task task, TimeSpan wait)
    {
        try
        {
            await task.WaitAsync(wait, timeProvider);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private Task OnConnectionReconnecting(Exception? exception)
    {
        _connectionEventDispatcher.HandleReconnecting();
        return Task.CompletedTask;
    }

    private Task OnConnectionReconnected(string? connectionId)
    {
        _connectionEventDispatcher.HandleReconnected();
        return Task.CompletedTask;
    }

    private async Task OnConnectionClosed(Exception? exception)
    {
        _connectionEventDispatcher.HandleClosed();

        // Refused by the hub's session check, which no rebuild gets past: the page goes to the
        // proxy instead (HubSessionRefused).
        if (HubRefusal.Is(exception))
        {
            _connectionEventDispatcher.HandleSessionRefused(HubRefusal.IsSignedOut(exception));
            return;
        }

        // On mobile, the browser suspends JS when backgrounded, so SignalR's automatic
        // reconnect can't run. When the app resumes the transport may be dead and queued
        // retries fail at once, firing Closed. Wait briefly then rebuild from scratch.
        await Task.Delay(_closedRetryDelay, timeProvider);
        await ReconnectIfNeededAsync();
    }

    private async Task RebuildAsync()
    {
        await TearDownAsync();
        await ReplaceAsync(FirstLiveAsync(OverlappingAttempts.Most, _disposal.Token));
    }

    // The connection there was is let go before the one replacing it is announced: what still ran on it ends
    // as lost, for the catch-up the announcement starts to take up again.
    private async Task ReplaceAsync(Task<BoundConnection> replacing)
    {
        _connectionEventDispatcher.HandleConnecting();
        await TearDownAsync();
        try
        {
            await HoldAsync(await replacing);
        }
        catch (Exception exception) when (HubRefusal.Is(exception))
        {
            _refused = true;
            _connectionEventDispatcher.HandleClosed();
            _connectionEventDispatcher.HandleSessionRefused(HubRefusal.IsSignedOut(exception));
        }
        catch when (_disposed)
        {
            // Let go of with the page.
        }
        catch
        {
            // Still unreachable (e.g. offline). Don't let the failure escape uncaught into
            // OnPageVisible. The online and visibility listeners fire only for a page backgrounded or a
            // network dropped, and a visible page whose renewal met a hub slow to let it in has neither
            // happen to it: it keeps trying by itself, as a first connect does.
            _connectionEventDispatcher.HandleClosed();
            _ = KeepTryingAsync();
        }
    }

    private async Task TearDownAsync()
    {
        if (_held is not { } held)
        {
            return;
        }

        // Detach all three first: the connection we're tearing down dispatches its callbacks
        // fire-and-forget off the receive loop, so leaving one attached lets a stale callback
        // later race the fresh connection — flip the UI to Disconnected or Reconnecting over a
        // live socket, fire a redundant reconnect, or advance the connection epoch (which
        // session recovery and catch-up are keyed on) for a transport that is already dead.
        _held = null;
        held.Connection.Closed -= OnConnectionClosed;
        held.Connection.Reconnecting -= OnConnectionReconnecting;
        held.Connection.Reconnected -= OnConnectionReconnected;
        await held.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await _disposal.CancelAsync();
        await TearDownAsync();
    }

    // A connection and the pushes hung on it, let go of together.
    private sealed record BoundConnection(IChatHubConnection Connection, IDisposable Pushes) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            Pushes.Dispose();
            return Connection.DisposeAsync();
        }
    }
}