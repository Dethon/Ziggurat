using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Domain.DTOs.Tunnel;

namespace Tests.Integration.Tunnels;

// The network between a household's server and the hub, as one a test can cut: every connection the
// server makes goes through here as bytes. It is cut the ways a network is — reset at both ends, gone
// silent with neither end told, reset at the hub alone, or reset after some number of bytes, which is
// most often partway through a message — and while it is down a new connection is refused.
internal sealed class CuttableLink : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<Connection, bool> _open = new();
    private readonly int _hub;
    private readonly Task _accepting;
    private int _made;

    // `on` every address for a server in a container, which is told HubFromContainers.
    public CuttableLink(int hub, IPAddress? on = null)
    {
        _hub = hub;
        _listener = new TcpListener(on ?? IPAddress.Loopback, 0);
        _listener.Start();
        _accepting = AcceptAsync();
    }

    // Where the server is told its hub is.
    public string Hub => $"ws://localhost:{((IPEndPoint)_listener.LocalEndpoint).Port}{TunnelProtocol.Path}";

    public string HubFromContainers =>
        $"ws://host.docker.internal:{((IPEndPoint)_listener.LocalEndpoint).Port}{TunnelProtocol.Path}";

    // A connection made while it is down is reset at once. One already made is not touched.
    public bool Down { get; set; }

    // How many connections the server has made, whatever became of them.
    public int Made => Volatile.Read(ref _made);

    // Both ends of every connection are reset.
    public void Cut()
    {
        foreach (var connection in _open.Keys)
        {
            connection.Reset();
        }
    }

    // Nothing more passes on any connection there is now, and neither end is told.
    public void Silence()
    {
        foreach (var connection in _open.Keys)
        {
            connection.Silent = true;
        }
    }

    // The hub's end of every connection there is now is reset, and the server's is left open and silent:
    // the hub knows at once, and the server has only its own pings to find out by.
    public void CutAtTheHub()
    {
        foreach (var connection in _open.Keys)
        {
            connection.ResetAtTheHub();
        }
    }

    // Every connection there is now is reset once this many more bytes have passed on it, in either
    // direction.
    public void CutAfter(long bytes)
    {
        foreach (var connection in _open.Keys)
        {
            connection.ResetAfter(bytes);
        }
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                _ = PassAsync(await _listener.AcceptTcpClientAsync(_stopping.Token));
            }
        }
        // Or the listener stopped between two accepts, which says "Not listening" rather than that it was stopped.
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException
                                   || (ex is InvalidOperationException && _stopping.IsCancellationRequested))
        {
        }
    }

    private async Task PassAsync(TcpClient server)
    {
        // Asked before it is counted: a test that waits for the count may put the link back up at once,
        // and this connection is one that was made while it was down.
        var down = Down;
        using var hub = new TcpClient();
        using var connection = new Connection(server, hub);
        // Open before it is counted, so a cut made the moment the count is seen reaches it, however long the
        // hub then takes to answer.
        _open[connection] = true;
        Interlocked.Increment(ref _made);
        try
        {
            if (down)
            {
                connection.Reset();
                return;
            }

            await hub.ConnectAsync(IPAddress.Loopback, _hub, _stopping.Token);
            server.NoDelay = hub.NoDelay = true;
            await Task.WhenAny(
                connection.PassAsync(server, hub, _stopping.Token), connection.PassAsync(hub, server, _stopping.Token));
            if (connection.HubIsGone)
            {
                // Disposed of with the hub's, the server's end would be closed, and the server told.
                await Task.Delay(Timeout.Infinite, _stopping.Token);
            }
        }
        // A cut before the hub answered disposed of the sockets under the dial.
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            _open.TryRemove(connection, out _);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        _listener.Stop();
        Cut();
        await _accepting;
        _stopping.Dispose();
    }

    private sealed class Connection(TcpClient server, TcpClient hub) : IDisposable
    {
        private long _left = long.MaxValue;
        private int _reset;

        public bool Silent { get; set; }

        public bool HubIsGone { get; private set; }

        public void ResetAtTheHub()
        {
            Silent = HubIsGone = true;
            hub.Client.LingerState = new LingerOption(true, 0);
            hub.Client.Dispose();
        }

        public void ResetAfter(long bytes) => Interlocked.Exchange(ref _left, bytes);

        public void Reset()
        {
            if (Interlocked.Exchange(ref _reset, 1) != 0)
            {
                return;
            }

            // A client that is already closed has no socket left to reset.
            foreach (var end in new[] { server.Client, hub.Client }.OfType<Socket>())
            {
                try
                {
                    end.LingerState = new LingerOption(true, 0);
                    end.Dispose();
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                }
            }
        }

        public async Task PassAsync(TcpClient from, TcpClient to, CancellationToken ct)
        {
            var buffer = new byte[16 * 1024];
            try
            {
                var (source, target) = (from.GetStream(), to.GetStream());
                while (await source.ReadAsync(buffer, ct) is > 0 and var read)
                {
                    if (Silent)
                    {
                        // Held, not ended: an end that hears its connection close has been told.
                        await Task.Delay(Timeout.Infinite, ct);
                    }

                    var left = Interlocked.Add(ref _left, -read);
                    if (left >= 0)
                    {
                        await target.WriteAsync(buffer.AsMemory(0, read), ct);
                        continue;
                    }

                    if (read + left is > 0 and var last)
                    {
                        await target.WriteAsync(buffer.AsMemory(0, (int)last), ct);
                    }

                    Reset();
                    return;
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException
                                           or ObjectDisposedException or InvalidOperationException)
            {
            }
        }

        public void Dispose()
        {
            server.Dispose();
            hub.Dispose();
        }
    }
}