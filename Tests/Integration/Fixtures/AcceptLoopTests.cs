using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Shouldly;

namespace Tests.Integration.Fixtures;

public class AcceptLoopTests
{
    // A loop stopped while connections arrive: between two accepts it asks the stopped listener for the next,
    // which says "Not listening" rather than that it was cancelled, and the server's test failed in its teardown.
    [Fact]
    public async Task ALoopStoppedWhileConnectionsArrive_EndsQuietly()
    {
        var failures = new ConcurrentBag<Exception>();
        await Parallel.ForEachAsync(Enumerable.Range(0, 200), new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (_, _) =>
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var stopping = new CancellationTokenSource();
            var accepted = 0;
            var loop = AcceptLoop.RunAsync(listener, stopping.Token, client =>
            {
                Interlocked.Increment(ref accepted);
                client.Dispose();
            });
            using var arriving = new CancellationTokenSource();
            var clients = new ConcurrentBag<TcpClient>();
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
            await Eventually.Until(() => Volatile.Read(ref accepted) > 3, "connections arriving");

            await stopping.CancelAsync();
            listener.Stop();
            try
            {
                await loop;
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }

            await arriving.CancelAsync();
            await arrivals;
            foreach (var client in clients)
            {
                client.Dispose();
            }
        });

        failures.Select(ex => ex.GetType().Name + ": " + ex.Message).Distinct().ShouldBeEmpty();
    }
}