using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Tests.Integration.Fixtures;

// Tells a request held back by Nagle's algorithm — its second write waiting for an acknowledgement
// the other end holds for its delayed-ACK timer — from one that is not, on a loopback.
internal static class DelayedAck
{
    // Half Linux's 40 ms minimum delayed ACK: a request held back is never under it — with Nagle on,
    // all fifteen read 43.6 to 50 ms — and one that is not runs in a couple of milliseconds. The
    // fastest rather than the median: load only ever adds time, and with a second suite running the
    // median of requests that were not held back read 28 and 42 ms.
    public const double FloorMs = 20;

    public static async Task<double> FastestMsAsync(Func<Task> request)
    {
        await request();
        var times = new List<double>();
        for (var i = 0; i < 15; i++)
        {
            var started = Stopwatch.GetTimestamp();
            await request();
            times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        return times.Min();
    }
}

// Every `request` bytes a connection sends are answered (with one byte, unless told what), and nothing before the last of them:
// the other end a request in several writes is held back by.
internal sealed class AnsweringListener : IAsyncDisposable
{
    private readonly TcpListener _listener = TestPort.Listen();
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _accepting;
    private readonly int _request;
    private readonly byte[] _answer;

    public AnsweringListener(int request, byte[]? answer = null)
    {
        (_request, _answer) = (request, answer ?? new byte[1]);
        _accepting = AcceptLoop.RunAsync(_listener, _stopping.Token, connection => _ = AnswerAsync(connection));
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    private async Task AnswerAsync(TcpClient connection)
    {
        using (connection)
        {
            try
            {
                var stream = connection.GetStream();
                var request = new byte[_request];
                while (true)
                {
                    await stream.ReadExactlyAsync(request, _stopping.Token);
                    await stream.WriteAsync(_answer, _stopping.Token);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        TestPort.Stop(_listener);
        await _accepting;
        _stopping.Dispose();
    }
}