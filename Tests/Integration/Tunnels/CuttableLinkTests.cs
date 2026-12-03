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