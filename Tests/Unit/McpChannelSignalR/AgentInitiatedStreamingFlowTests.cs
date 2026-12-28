using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using McpChannelSignalR.McpTools;
using McpChannelSignalR.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;

namespace Tests.Unit.McpChannelSignalR;

public class AgentInitiatedStreamingFlowTests
{
    [Fact]
    public async Task AttachThenSendReply_DeliversChunksAndCompletionToLiveSubscriber()
    {
        // The full channel-server flow for a download alert, through the same MCP tool
        // entrypoints the agent invokes: turn-start attach, then send_reply chunks. The
        // subscriber plays the role of a browser that resumed after OnStreamStarted.
        var sessionService = new SessionService();
        var streamService = new StreamService(
            sessionService,
            new Mock<IThreadStateStore>().Object,
            new Mock<IPushNotificationService>().Object,
            TimeProvider.System,
            new Mock<ILogger<StreamService>>().Object);
        var hubSender = new Mock<IHubNotificationSender>();
        var services = new ServiceCollection()
            .AddSingleton(sessionService)
            .AddSingleton(streamService)
            .AddSingleton<IStreamService>(streamService)
            .AddSingleton(hubSender.Object)
            .AddSingleton(SharedTopic())
            .BuildServiceProvider();
        sessionService.StartSession("topic-1", "jack", 7, 42, "default", "Downloads");

        await CreateConversationTool.McpRun(
            "jack", string.Empty, "fran", services,
            initialPrompt: "[download-complete] film.mkv", address: null, existingConversationId: "7:42");

        var subscription = streamService.Join("topic-1").ShouldNotBeNull().Live;

        await SendReplyTool.McpRun("7:42", "Your download finished: film.mkv", ReplyContentType.Text, false, "m1", services);
        await SendReplyTool.McpRun("7:42", string.Empty, ReplyContentType.StreamComplete, true, null, services);

        var received = new List<ChatStreamMessage>();
        await foreach (var msg in subscription.ReadAllAsync())
        {
            received.Add(msg);
        }

        received.ShouldContain(m => m.Content == "Your download finished: film.mkv" && m.MessageId == "m1");
        received.ShouldContain(m => m.IsComplete);
        streamService.IsStreaming("topic-1").ShouldBeFalse();
        hubSender.Verify(s => s.SendToGroupAsync(
            "space:home:default",
            "OnStreamStarted",
            It.Is<StreamStartedNotification>(n => n.TopicId == "topic-1"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // A fire runs in a conversation of its own at the agent, which a stop of the topic it is told in never reaches: the
    // stop ends its stream here, and it goes on and is kept as it ends.
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task AFireThatEndsAfterItsTopicWasStopped_IsSettledThen(bool stopped, int settled)
    {
        var sessionService = new SessionService();
        var streamService = new StreamService(
            sessionService, new Mock<IThreadStateStore>().Object, new Mock<IPushNotificationService>().Object,
            TimeProvider.System, new Mock<ILogger<StreamService>>().Object);
        var hubSender = new Mock<IHubNotificationSender>();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(sessionService)
            .AddSingleton(streamService)
            .AddSingleton<IStreamService>(streamService)
            .AddSingleton(hubSender.Object)
            .AddSingleton(SharedTopic())
            .AddSingleton<StopNews>()
            .BuildServiceProvider();
        sessionService.StartSession("topic-1", "jack", 7, 42, "default", "Downloads");
        await CreateConversationTool.McpRun(
            "jack", string.Empty, "fran", services,
            initialPrompt: "[download-complete] film.mkv", address: null, existingConversationId: "7:42", turnKey: "k1");
        if (stopped)
        {
            await streamService.StopAsync("topic-1", _ => Task.CompletedTask);
        }

        await SendReplyTool.McpRun("7:42", "Your download finished", ReplyContentType.Text, false, "m1", services, "k1", true);
        hubSender.Verify(s => s.SendToGroupAsync(It.IsAny<string>(), "OnStopSettled", It.IsAny<object>()), Times.Never);
        await SendReplyTool.McpRun("7:42", string.Empty, ReplyContentType.StreamComplete, true, null, services, "k1", true);

        hubSender.Verify(s => s.SendToGroupAsync(
            "space:home:default", "OnStopSettled", new StopSettledNotification("topic-1", "default"),
            It.IsAny<CancellationToken>()), Times.Exactly(settled));
    }

    // The fire a stop cut from the topic goes on at the agent, and what it says then is no part of the reply somebody asked
    // for since, nor its end that reply's. Its first word may come before the stop or after it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFireThatGoesOnAfterItsTopicWasStopped_LeavesTheReplyRunningThereSinceAlone(bool saidSomething)
    {
        var sessionService = new SessionService();
        var streamService = new StreamService(
            sessionService, new Mock<IThreadStateStore>().Object, new Mock<IPushNotificationService>().Object,
            TimeProvider.System, new Mock<ILogger<StreamService>>().Object);
        var hubSender = new Mock<IHubNotificationSender>();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(sessionService)
            .AddSingleton(streamService)
            .AddSingleton<IStreamService>(streamService)
            .AddSingleton(hubSender.Object)
            .AddSingleton(SharedTopic())
            .AddSingleton<StopNews>()
            .BuildServiceProvider();
        sessionService.StartSession("topic-1", "jack", 7, 42, "default", "Downloads");
        await CreateConversationTool.McpRun(
            "jack", string.Empty, "fran", services,
            initialPrompt: "[download-complete] film.mkv", address: null, existingConversationId: "7:42", turnKey: "fire");
        if (saidSomething)
        {
            await SendReplyTool.McpRun("7:42", "Your download", ReplyContentType.Text, false, "m1", services, "fire", true);
        }

        await streamService.StopAsync("topic-1", _ => Task.CompletedTask);
        streamService.OpenOrHold("topic-1", new Account("home", "fran"));
        await SendReplyTool.McpRun("7:42", "It is", ReplyContentType.Text, false, "m2", services, "asked", false);
        await SendReplyTool.McpRun("7:42", " finished", ReplyContentType.Text, false, "m1", services, "fire", true);
        await SendReplyTool.McpRun("7:42", string.Empty, ReplyContentType.StreamComplete, true, null, services, "fire", true);

        var running = streamService.GetStreamState("topic-1").ShouldNotBeNull();
        running.BufferedMessages.Select(m => m.Content).ShouldBe(["It is"]);
        hubSender.Verify(s => s.SendToGroupAsync(
            "space:home:default", "OnStopSettled", new StopSettledNotification("topic-1", "default"),
            It.IsAny<CancellationToken>()), Times.Once);

        await SendReplyTool.McpRun("7:42", string.Empty, ReplyContentType.StreamComplete, true, null, services, "asked", false);
        streamService.IsStreaming("topic-1").ShouldBeFalse();
    }

    // The conversation's topic, which the household shares: its news is its household's space's.
    private static IThreadStateStore SharedTopic()
    {
        var store = new Mock<IThreadStateStore>();
        store.Setup(s => s.GetTopicByChatIdAndThreadIdAsync("jack", 7, 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TopicMetadata("topic-1", 7, 42, "jack", "Downloads", DateTimeOffset.UtcNow, null,
                OwnerId: "fran", TenantId: "home", Shared: true));
        return store.Object;
    }
}