using System.Net;
using System.Net.Sockets;

namespace Tests.Integration.Fixtures;

// Two ends of one TCP connection over loopback, made through one listener for the whole run: a listener for
// each pair was a port for each (TestPort says what that costs).
internal static class LoopbackPair
{
    private static readonly Lazy<TcpListener> _listener = new(() => TestPort.Listen());

    // One at a time, so the connection accepted is the one just made.
    private static readonly SemaphoreSlim _connecting = new(1);

    public static async Task<(TcpClient Client, TcpClient Server)> ConnectAsync()
    {
        await _connecting.WaitAsync();
        try
        {
            var client = new TcpClient();
            var accepting = _listener.Value.AcceptTcpClientAsync();
            await client.ConnectAsync((IPEndPoint)_listener.Value.LocalEndpoint);
            return (client, await accepting);
        }
        finally
        {
            _connecting.Release();
        }
    }
}