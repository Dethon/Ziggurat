using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.Extensions;
using Domain.Monitor;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain;

//   ChatMonitorTests.cs             what a turn hands the agent, warmup order, first-reply latency
//   ChatMonitorTests.Sequencing.cs  turns serialise within a conversation, run concurrently across them
//   ChatMonitorTests.Commands.cs    /cancel and /clear against running and queued turns
//   ChatMonitorTests.Faults.cs      failures in the turn, its setup and its teardown
//   ChatMonitorTests.Routing.cs     which channel a reply goes to, and when a channel is announced
// A message written from inside a turn's gate arrives strictly while that turn runs, rather than
// racing it at startup.
public partial class ChatMonitorTests
{
    [Fact]
    public async Task Monitor_VoiceMessageWithSatelliteId_SetsSatelliteIdOnUserMessage()
    {
        var threadResolver = MonitorTestMocks.CreateThreadResolver();
        var message = new ChannelMessage
        {
            ConversationId = "conv-1",
            Content = "lights on",
            Sender = "household",
            ChannelId = "voice",
            SatelliteId = "kitchen-01"
        };
        var channel = MonitorTestMocks.CreateChannel(channelId: "voice", messages: message);
        var fakeAgent = MonitorTestMocks.CreateAgent();
        var agentFactory = MonitorTestMocks.CreateAgentFactory(fakeAgent);

        var monitor = new ChatMonitor(
            [channel],
            agentFactory,
            threadResolver,
            new Mock<IMetricsPublisher>().Object,
            null,
            new Mock<ILogger<ChatMonitor>>().Object,
            TestAssertions.Verifier());

        await monitor.Monitor(CancellationToken.None);

        fakeAgent.ReceivedMessages.TryDequeue(out var messages).ShouldBeTrue();
        var userMessage = messages!.ShouldHaveSingleItem();
        userMessage.GetSatelliteId().ShouldBe("kitchen-01");
    }

    // WebChat's voice mode marks the turn; the message the conversation keeps carries the mark, which
    // is what the chat client reads to send the voice rules beside it (SpokenTurnNote).
    [Fact]
    public async Task Monitor_ASpokenTurn_IsKeptAsSpoken()
    {
        var threadResolver = MonitorTestMocks.CreateThreadResolver();
        var message = new ChannelMessage
        {
            ConversationId = "conv-1",
            Content = "lights on",
            Sender = "fran",
            ChannelId = "signalr",
            Spoken = true
        };
        var channel = MonitorTestMocks.CreateChannel(channelId: "signalr", messages: message);
        var fakeAgent = MonitorTestMocks.CreateAgent();
        var agentFactory = MonitorTestMocks.CreateAgentFactory(fakeAgent);

        var monitor = new ChatMonitor(
            [channel],
            agentFactory,
            threadResolver,
            new Mock<IMetricsPublisher>().Object,
            null,
            new Mock<ILogger<ChatMonitor>>().Object,
            TestAssertions.Verifier());

        await monitor.Monitor(CancellationToken.None);

        fakeAgent.ReceivedMessages.TryDequeue(out var messages).ShouldBeTrue();
        messages!.ShouldHaveSingleItem().IsSpoken().ShouldBeTrue();
    }

    [Fact]
    public async Task Monitor_AwaitsWarmupBeforeStreaming_Deterministically()
    {
        // Slow warmup: were it fire-and-forget, streaming would start first.
        var threadResolver = MonitorTestMocks.CreateThreadResolver();
        var message = MonitorTestMocks.CreateChannelMessage();
        var channel = MonitorTestMocks.CreateChannel(messages: message);
        var fakeAgent = new FakeAiAgent { WarmupDelay = TimeSpan.FromMilliseconds(150) };
        var agentFactory = MonitorTestMocks.CreateAgentFactory(fakeAgent);

        var monitor = new ChatMonitor(
            [channel],
            agentFactory,
            threadResolver,
            new Mock<IMetricsPublisher>().Object,
            null,
            new Mock<ILogger<ChatMonitor>>().Object,
            TestAssertions.Verifier());

        await monitor.Monitor(CancellationToken.None);

        fakeAgent.Events.ToArray().ShouldBe(["warmup", "run", "run-complete"]);
    }

    [Fact]
    public async Task Monitor_AgentStreamsContent_PublishesFirstReplyLatencyOnce()
    {
        var message = MonitorTestMocks.CreateChannelMessage();
        var channel = MonitorTestMocks.CreateChannel(messages: message);
        var fakeAgent = new FakeAiAgent
        {
            UpdatesToYield =
            [
                new AgentResponseUpdate { Contents = [new TextContent("hello")] },
                new AgentResponseUpdate { Contents = [new TextContent("world")] }
            ]
        };
        var published = new List<MetricEvent>();
        var metrics = new Mock<IMetricsPublisher>();
        metrics.Setup(m => m.Publish(It.IsAny<MetricEvent>()))
            .Callback((MetricEvent e) => { lock (published) { published.Add(e); } });

        var monitor = new ChatMonitor(
            [channel],
            MonitorTestMocks.CreateAgentFactory(fakeAgent),
            MonitorTestMocks.CreateThreadResolver(),
            metrics.Object,
            null,
            Mock.Of<ILogger<ChatMonitor>>(),
            TestAssertions.Verifier());

        await monitor.Monitor(CancellationToken.None);

        var firstReply = published.OfType<LatencyEvent>()
            .Where(e => e.Stage == LatencyStage.FirstReply)
            .ShouldHaveSingleItem();
        firstReply.DurationMs.ShouldBeGreaterThanOrEqualTo(0);
        firstReply.ConversationId.ShouldBe("conv-1");
    }

    [Fact]
    public async Task Monitor_AgentYieldsNoContent_DoesNotPublishFirstReply()
    {
        var message = MonitorTestMocks.CreateChannelMessage();
        var channel = MonitorTestMocks.CreateChannel(messages: message);
        var fakeAgent = MonitorTestMocks.CreateAgent();
        var published = new List<MetricEvent>();
        var metrics = new Mock<IMetricsPublisher>();
        metrics.Setup(m => m.Publish(It.IsAny<MetricEvent>()))
            .Callback((MetricEvent e) => { lock (published) { published.Add(e); } });

        var monitor = new ChatMonitor(
            [channel],
            MonitorTestMocks.CreateAgentFactory(fakeAgent),
            MonitorTestMocks.CreateThreadResolver(),
            metrics.Object,
            null,
            Mock.Of<ILogger<ChatMonitor>>(),
            TestAssertions.Verifier());

        await monitor.Monitor(CancellationToken.None);

        // Guard against a vacuous pass: the run must have actually completed a turn.
        channel.SentReplies.ShouldContain(r => r.ContentType == ReplyContentType.StreamComplete);
        published.OfType<LatencyEvent>().ShouldNotContain(e => e.Stage == LatencyStage.FirstReply);
    }
}