using System.Net;
using System.Net.Sockets;
using Shouldly;

namespace Tests.Integration.Tunnels;

public class CuttableLinkTests
{
    // A test waits for the count and cuts at once, as TunnelResumeTests does every round: a connection
    // counted while the link was still reaching the hub was left up by that cut, and the test waited out
    // its minute for a reconnect the server had no reason to make.
    [Fact]
    public async Task AConnectionCountedBeforeTheHubAnswers_IsResetByACut()
    {
        using var hub = new TcpListener(IPAddress.Loopback, 0);
        hub.Start(backlog: 0);
        var queued = await FillAsync(((IPEndPoint)hub.LocalEndpoint).Port);
        try
        {
            await using var link = new CuttableLink(((IPEndPoint)hub.LocalEndpoint).Port);
            using var server = new TcpClient();
            await server.ConnectAsync(IPAddress.Loopback, new Uri(link.Hub).Port);
            await Eventually.Until(() => link.Made == 1, "the connection is counted");

            link.Cut();

            var read = server.GetStream().ReadAsync(new byte[1]).AsTask();
            (await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(5))) == read).ShouldBeTrue("the cut reset it");
        }
        finally
        {
            queued.ForEach(c => c.Dispose());
        }
    }

    // A connection taken as the link is disposed of: its accept loop asked the stopped listener for the next,
    // which says "Not listening" rather than that it was cancelled, and the test failed in its teardown.
    [Fact]
    public async Task ALinkDisposedOfWhileConnectionsArrive_EndsQuietly()
    {
        using var hub = new TcpListener(IPAddress.Loopback, 0);
        hub.Start();
        var failures = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, 200), new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (_, _) =>
        {
            var link = new CuttableLink(((IPEndPoint)hub.LocalEndpoint).Port);
            var port = new Uri(link.Hub).Port;
            using var arriving = new CancellationTokenSource();
            var clients = new System.Collections.Concurrent.ConcurrentBag<TcpClient>();
            var arrivals = Task.Run(async () =>
            {
                while (!arriving.IsCancellationRequested)
                {
                    var client = new TcpClient();
                    clients.Add(client);
                    try
                    {
                        await client.ConnectAsync(IPAddress.Loopback, port, arriving.Token);
                    }
                    catch (Exception ex) when (ex is SocketException or OperationCanceledException)
                    {
                    }
                }
            });
            await Eventually.Until(() => link.Made > 3, "connections arriving");
            try
            {
                await link.DisposeAsync();
            }
            catch (InvalidOperationException)
            {
                Interlocked.Increment(ref failures);
            }

            await arriving.CancelAsync();
            await arrivals;
            foreach (var client in clients)
            {
                client.Dispose();
            }
        });

        failures.ShouldBe(0);
    }

    // A hub never accepting, whose queue is full: the link's own dial to it hangs, as one under load is slow.
    private static async Task<List<TcpClient>> FillAsync(int port)
    {
        var queued = new List<TcpClient>();
        while (true)
        {
            var client = new TcpClient();
            queued.Add(client);
            using var late = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            try
            {
                await client.ConnectAsync(IPAddress.Loopback, port, late.Token);
            }
            catch (OperationCanceledException)
            {
                return queued;
            }
        }
    }
}