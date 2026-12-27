using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Security;
using Infrastructure.Clients.Channels;
using Mcp.Hosting;
using McpChannelSignalR.McpTools;
using McpChannelSignalR.Services;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Tests.Integration.McpServers;

namespace Tests.Integration.Channels;

// What the chat hub answers send_reply with reaches the agent over the real hop: the hub's own tool, its
// answer read by the agent's connection. A turn's end answered with the turn keys a stop handed back is
// how the agent learns, before it starts its next turn, not to run a steer its sender has back.
public class McpChannelConnectionReplyReceiptTests
{
    private const string Refused = "conv-refused";

    private sealed record ProbeSettings(string Name) : IMcpHostSettings
    {
        public McpGateSettings Mcp => McpTestSecret.Gate;
    }

    // A stop handed back "steer-1" in conversation conv-1: a turn's end there is answered with it. In conv-3
    // the turn's end drew two steers together, which it is answered with.
    private sealed class StoppedStreams : IStreamService
    {
        public Task<bool> WriteReplyAsync(SendReplyParams p) =>
            p.ConversationId == Refused ? throw new InvalidOperationException("no such conversation") : Task.FromResult(true);

        public ReplyReceipt ReceiptFor(SendReplyParams p) => p switch
        {
            { IsComplete: true, ConversationId: "conv-1" } => new ReplyReceipt(["steer-1"]),
            { IsComplete: true, ConversationId: "conv-3" } => ReplyReceipt.None with { SteeredTogether = ["steer-1", "steer-2"] },
            _ => ReplyReceipt.None
        };
    }

    [Theory]
    [InlineData("conv-1", true, new[] { "steer-1" })]
    [InlineData("conv-1", false, new string[0])]
    public async Task ATurnsEnd_IsAnsweredWithTheTurnKeysTheHubSays_AndAnythingElseWithNone(
        string conversation, bool isComplete, string[] returned)
    {
        await using var server = await InMemoryMcpServer.StartAsync(services => services
            .AddSingleton<IStreamService, StoppedStreams>()
            .AddToolServer(new ProbeSettings("probe"))
            .WithTools<SendReplyTool>());
        await using var connection = new McpChannelConnection("signalr", mcpSecret: McpTestSecret.Value, callTokens: McpTestSecret.CallTokens);
        await connection.ConnectAsync(server.Endpoint, CancellationToken.None);

        var receipt = await connection.SendReplyAsync(new SendReplyParams
        {
            ConversationId = conversation,
            Content = "",
            ContentType = isComplete ? ReplyContentType.StreamComplete : ReplyContentType.Text,
            IsComplete = isComplete
        }, CancellationToken.None);

        receipt.ReturnedTurnKeys.ShouldBe(returned);
    }

    [Fact]
    public async Task ATurnsEndThatDrewSteersTogether_IsAnsweredWithThoseSteers()
    {
        await using var server = await InMemoryMcpServer.StartAsync(services => services
            .AddSingleton<IStreamService, StoppedStreams>()
            .AddToolServer(new ProbeSettings("probe"))
            .WithTools<SendReplyTool>());
        await using var connection = new McpChannelConnection("signalr", mcpSecret: McpTestSecret.Value, callTokens: McpTestSecret.CallTokens);
        await connection.ConnectAsync(server.Endpoint, CancellationToken.None);

        var receipt = await connection.SendReplyAsync(new SendReplyParams
        {
            ConversationId = "conv-3", Content = "", ContentType = ReplyContentType.StreamComplete, IsComplete = true
        }, CancellationToken.None);

        receipt.SteeredTogether.ShouldBe(["steer-1", "steer-2"]);
        receipt.ReturnedTurnKeys.ShouldBeEmpty();
    }

    // Refused by the channel, the reply is on nobody's screen: read as an answer that names nothing, it was
    // counted as delivered.
    [Fact]
    public async Task AReplyTheChannelRefuses_IsNoReceipt()
    {
        await using var server = await InMemoryMcpServer.StartAsync(services => services
            .AddSingleton<IStreamService, StoppedStreams>()
            .AddToolServer(new ProbeSettings("probe"))
            .WithTools<SendReplyTool>());
        await using var connection = new McpChannelConnection("signalr", mcpSecret: McpTestSecret.Value, callTokens: McpTestSecret.CallTokens);
        await connection.ConnectAsync(server.Endpoint, CancellationToken.None);

        var refused = await Should.ThrowAsync<InvalidOperationException>(() => connection.SendReplyAsync(new SendReplyParams
        {
            ConversationId = Refused, Content = "hola", ContentType = ReplyContentType.Text, IsComplete = false
        }, CancellationToken.None));

        refused.Message.ShouldContain("signalr");
    }
}