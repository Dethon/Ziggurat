using Domain.Contracts;
using Domain.DTOs.WebChat;
using Infrastructure.Clients.Channels;
using McpChannelSignalR.McpTools;
using McpChannelSignalR.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Tests.Integration.McpServers;

namespace Tests.Integration.Channels;

// The word that a stop is settled, across the boundary it crosses: the agent's channel connection says it to WebChat over
// MCP, and WebChat tells the pages that may see the topic, in the space they hear it in.
public sealed class McpChannelConnectionSettleStopTests
{
    private readonly Mock<IThreadStateStore> _threads = new();
    private readonly Mock<IHubNotificationSender> _hub = new();
    private readonly SessionService _sessions = new();

    [Theory]
    [InlineData(false, "space:home:default")]
    [InlineData(true, "space:home:default:user:fran", "space:home:default:sees-all")]
    public async Task AStopSettled_IsToldToWhoeverMaySeeItsTopic(bool isPrivate, params string[] groups)
    {
        GivenTheTopic("default", isPrivate);

        await SettleAsync();

        Told().ShouldBe(groups.Select(group => (group, "OnStopSettled", (object)new StopSettledNotification("topic-1", "default"))),
            ignoreOrder: true);
    }

    // A removed space's topics are listed, and heard of, in the default one, which the open page's session says.
    [Fact]
    public async Task AStopSettled_IsHeardInTheSpaceThePagesHaveItOpenIn()
    {
        GivenTheTopic("removed", isPrivate: false);
        _sessions.StartSession("topic-1", "jonas", 11, 22, "default");

        await SettleAsync();

        Told().ShouldHaveSingleItem().Group.ShouldBe("space:home:default");
    }

    // The agent dials the hub again while the pages, on connections of their own, notice nothing: unsaid, the stopped
    // reply stayed on them without its actions.
    [Fact]
    public async Task AStopSettledWhileTheAgentIsAway_IsToldOnceItIsBack()
    {
        GivenTheTopic("default", isPrivate: false);
        await using var server = await StartAsync();
        await using var connection = new McpChannelConnection("signalr");

        var settling = connection.SettleStopAsync("11:22", "jonas", CancellationToken.None);
        settling.IsCompleted.ShouldBeFalse();
        await connection.ConnectAsync(server.Endpoint, CancellationToken.None);
        await settling;

        Told().ShouldHaveSingleItem().Method.ShouldBe("OnStopSettled");
    }

    [Fact]
    public async Task AStopThatDeletedItsTopic_IsToldToNobody()
    {
        await SettleAsync();

        Told().ShouldBeEmpty();
    }

    private void GivenTheTopic(string space, bool isPrivate) =>
        _threads.Setup(t => t.GetTopicByChatIdAndThreadIdAsync("jonas", 11, 22, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TopicMetadata("topic-1", 11, 22, "jonas", "Dinner", DateTimeOffset.UtcNow, null, SpaceSlug: space, OwnerId: "fran", TenantId: "home", Shared: !isPrivate));

    private async Task SettleAsync()
    {
        await using var server = await StartAsync();
        await using var connection = new McpChannelConnection("signalr");
        await connection.ConnectAsync(server.Endpoint, CancellationToken.None);

        await connection.SettleStopAsync("11:22", "jonas", CancellationToken.None);
    }

    private Task<RunningServer> StartAsync() => InMemoryMcpServer.StartAsync(services => services
        .AddSingleton(_threads.Object)
        .AddSingleton(_hub.Object)
        .AddSingleton(_sessions)
        .AddSingleton<StopNews>()
        .AddMcpServer()
        .WithHttpTransport()
        .WithTools<SettleStopTool>());

    private IReadOnlyList<(string Group, string Method, object Notification)> Told() =>
        [.. _hub.Invocations.Select(i => ((string)i.Arguments[0]!, (string)i.Arguments[1]!, i.Arguments[2]!))];
}