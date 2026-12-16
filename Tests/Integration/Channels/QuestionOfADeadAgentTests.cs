using Domain.DTOs.Channel;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Server;
using Shouldly;
using Tests.Integration.McpServers;

namespace Tests.Integration.Channels;

// A question waits on its call, and an agent that dies says nothing first: no cancellation, only a
// socket that closes. The channel hears that, as the call's token, so the question ends with its asker.
public sealed class QuestionOfADeadAgentTests
{
    [Fact]
    public async Task AnAgentGoneWithoutAWord_EndsTheCallThatWaitsOnItsPerson()
    {
        var waiting = new Waiting();
        await using var server = await InMemoryMcpServer.StartAsync(services => services
            .AddSingleton(waiting)
            .AddMcpServer().WithHttpTransport().WithTools<WaitingTool>());
        // Every socket the client opens, so they can be cut as a dead process's are: at once and unannounced.
        var opened = new System.Collections.Concurrent.ConcurrentBag<System.Net.Sockets.Socket>();
        var sockets = new SocketsHttpHandler
        {
            ConnectCallback = async (context, ct) =>
            {
                var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
                await socket.ConnectAsync(context.DnsEndPoint, ct);
                opened.Add(socket);
                return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            }
        };
        var http = new HttpClient(sockets);
        var client = await McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(server.Endpoint) }, http, ownsHttpClient: false));
        _ = client.CallToolAsync(ChannelProtocol.AskQuestionTool).AsTask();
        await waiting.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        opened.ToList().ForEach(socket => socket.Close(0));

        await waiting.Ended.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // A stopped turn cancels its own call and keeps its connection: the channel hears that too, and it
    // is all that ends a call the stop took off the page without answering (ChatHub.CancelTopic).
    [Fact]
    public async Task ATurnStoppedAtItsCall_EndsTheCallThatWaitsOnItsPerson_WithItsConnectionKept()
    {
        var waiting = new Waiting();
        await using var server = await InMemoryMcpServer.StartAsync(services => services
            .AddSingleton(waiting)
            .AddMcpServer().WithHttpTransport().WithTools<WaitingTool>());
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(server.Endpoint) }));
        using var turn = new CancellationTokenSource();
        var call = client.CallToolAsync(ChannelProtocol.AskQuestionTool, cancellationToken: turn.Token).AsTask();
        await waiting.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await turn.CancelAsync();

        await waiting.Ended.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Should.ThrowAsync<OperationCanceledException>(() => call);
        (await client.ListToolsAsync()).ShouldHaveSingleItem();
    }

    private sealed class Waiting
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [McpServerToolType]
    private sealed class WaitingTool
    {
        [McpServerTool(Name = ChannelProtocol.AskQuestionTool)]
        public static async Task<string> Ask(Waiting waiting, CancellationToken ct)
        {
            waiting.Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                waiting.Ended.TrySetResult();
            }

            return "";
        }
    }
}