using System.Net;
using System.Net.Sockets;

namespace Tests.Integration.Fixtures;

// An address nothing answers, failing at once on every host: a loopback listener that resets each
// connection once its caller has said something. A port assumed closed is not one — on WSL a connect to
// 127.0.0.1:1 is dropped rather than refused, and the caller waits out its whole connect timeout. Nor is one
// reset as it is accepted: .NET's HttpClient, on a busy machine, let the socket's own exception out where
// every caller is told of an HttpRequestException (Socket.RemoteEndPoint, read once connected).
public static class DeadEnd
{
    private static readonly Lazy<int> _port = new(() =>
    {
        var listener = TestPort.Listen();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                // One connection going wrong is no reason to stop answering the next: a stopped loop
                // would leave every later caller hanging on the listen backlog instead of refused.
                try
                {
                    _ = ResetOnceSpokenToAsync(await listener.AcceptTcpClientAsync());
                }
                catch (SocketException)
                {
                }
            }
        });
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    });

    private static async Task ResetOnceSpokenToAsync(TcpClient caller)
    {
        using (caller)
        {
            try
            {
                _ = await caller.Client.ReceiveAsync(new byte[1]);
                caller.Client.LingerState = new LingerOption(true, 0);
            }
            catch (SocketException)
            {
            }
        }
    }

    public static int Port => _port.Value;

    public static string Url(string path = "/") => $"http://127.0.0.1:{Port}{path}";
}