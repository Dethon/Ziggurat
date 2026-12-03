using System.Net;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Tests.Integration.Fixtures;

namespace Tests.Integration.AppsRunner;

// The relay in front of the real runner stands for nothing of the deployment's, so it must lose no run the
// deployment would not: the runner is reached through Docker Desktop's port forwarding, which the deployment
// never goes through, and one connection it dropped was a run lost to the apps server, so a test that counted
// runs or what they told saw one fewer.
public class RecordingRunnerTests
{
    [Fact]
    public async Task AConnectionTheWayToTheRunnerDrops_IsMadeAgain_AndTheRunIsNotLost()
    {
        var dropped = 0;
        var (port, runner) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
            var built = builder.Build();
            built.UseWebSockets();
            built.Run(async context =>
            {
                if (Interlocked.Increment(ref dropped) == 1)
                {
                    context.Abort();
                    return;
                }

                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                await socket.ReceiveAsync(new byte[1024], context.RequestAborted);
                await socket.SendAsync("{\"type\":\"end\",\"outcome\":\"done\",\"ms\":1}"u8.ToArray(), WebSocketMessageType.Text, true,
                    context.RequestAborted);
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, context.RequestAborted);
            });
            return built;
        });
        await using var _ = runner;
        await using var relay = await RecordingRunner.StartAsync(new Uri($"ws://127.0.0.1:{port}/"));

        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri(relay.Address), CancellationToken.None);
        await socket.SendAsync("{\"type\":\"run\",\"script\":\"\"}"u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
        var buffer = new byte[1024];
        var read = await socket.ReceiveAsync(buffer, CancellationToken.None);

        Encoding.UTF8.GetString(buffer, 0, read.Count).ShouldContain("\"outcome\":\"done\"");
        relay.Runs.ShouldBe(1);
    }
}