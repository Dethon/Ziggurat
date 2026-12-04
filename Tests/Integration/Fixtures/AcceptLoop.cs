using System.Net.Sockets;

namespace Tests.Integration.Fixtures;

// A test server's accept loop, which its owner ends by cancelling stopping and stopping the listener. A
// listener stopped between two accepts says "Not listening" rather than that it was cancelled, and a stop
// landing in an accept says it with a socket error or a disposed socket: each is the loop's end, not a
// failure of the test whose teardown awaits it (AcceptLoopTests).
public static class AcceptLoop
{
    public static async Task RunAsync(TcpListener listener, CancellationToken stopping, Action<TcpClient> accepted)
    {
        try
        {
            while (true)
            {
                accepted(await listener.AcceptTcpClientAsync(stopping));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException
                                   || (ex is InvalidOperationException && stopping.IsCancellationRequested))
        {
        }
    }
}