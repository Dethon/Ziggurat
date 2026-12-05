using Domain.Agents;
using Domain.Contracts;
using Domain.Monitor;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain;

public partial class ChatMonitorTests
{
    [Fact]
    public async Task Monitor_WithCancelCommand_CancelsWithoutWipingThread()
    {
        var mockStateStore = new Mock<IThreadStateStore>();
        var threadResolver = new ChatThreadResolver(mockStateStore.Object);
        var agentKey = new AgentKey("conv-1");
        var message = MonitorTestMocks.CreateChannelMessage(conversationId: "conv-1", content: "/cancel");
        var channel = MonitorTestMocks.CreateChannel(messages: message);
        var fakeAgent = MonitorTestMocks.CreateAgent();
        var agentFactory = MonitorTestMocks.CreateAgentFactory(fakeAgent);
        var logger = new Mock<ILogger<ChatMonitor>>();

        // Pre-resolve a context so we can verify cancellation
        var context = threadResolver.Resolve(agentKey);

        var monitor = new ChatMonitor(
            [channel],
            agentFactory,
            threadResolver,
            new Mock<IMetricsPublisher>().Object,
            null,
            logger.Object,
            TestAssertions.Verifier());

        await monitor.Monitor(CancellationToken.None);

        context.Cts.IsCancellationRequested.ShouldBeTrue();
        mockStateStore.Verify(s => s.DeleteAsync(It.IsAny<AgentKey>()), Times.Never);
    }

    [Fact]
    public async Task Monitor_CancelArrivingDuringATurn_CancelsTheRunningTurn()
    {
        // /cancel is the WebChat stop button; it must not queue behind the turn it stops, which here
        // never ends on its own.
        var channel = new FakeChannelConnection();
        channel.WriteMessage(MonitorTestMocks.CreateChannelMessage(content: "a long one"));
        var fakeAgent = new FakeAiAgent
        {
            TurnGate = ct =>
            {
                channel.WriteMessage(MonitorTestMocks.CreateChannelMessage(content: "/cancel"));
                channel.Complete();
                return Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
        };

        var monitor = new ChatMonitor(
            [channel],
            MonitorTestMocks.CreateAgentFactory(fakeAgent),
            MonitorTestMocks.CreateThreadResolver(),
            new Mock<IMetricsPublisher>().Object,
            null,
            Mock.Of<ILogger<ChatMonitor>>(),
            TestAssertions.Verifier());

        await monitor.Monitor(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        fakeAgent.Events.ToArray().ShouldBe(["warmup", "run"]);
    }

    [Fact]
    public async Task Monitor_ClearArrivingWithATurnQueued_DropsTheQueuedTurnAndLogsTheDrop()
    {
        // Commands dispatch ahead of queued turns, so /clear drops the queued "do X" on purpose (its
        // thread is being discarded), but the drop is logged, not silent.
        var channel = new FakeChannelConnection();
        channel.WriteMessage(MonitorTestMocks.CreateChannelMessage(content: "a long one"));
        var fakeAgent = new FakeAiAgent
        {
            TurnGate = ct =>
            {
                channel.WriteMessage(MonitorTestMocks.CreateChannelMessage(content: "do X"));
                channel.WriteMessage(MonitorTestMocks.CreateChannelMessage(content: "/clear"));
                channel.Complete();
                return Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
        };
        var stateStore = new Mock<IThreadStateStore>();
        stateStore.Setup(s => s.DeleteAsync(It.IsAny<AgentKey>())).Returns(Task.CompletedTask);
        var logger = new Mock<ILogger<ChatMonitor>>();

        var monitor = new ChatMonitor(
            [channel],
            MonitorTestMocks.CreateAgentFactory(fakeAgent),
            new ChatThreadResolver(stateStore.Object),
            new Mock<IMetricsPublisher>().Object,
            null,
            logger.Object,
            TestAssertions.Verifier());

        await monitor.Monitor(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        fakeAgent.Events.ToArray().ShouldBe(["warmup", "run"]);
        stateStore.Verify(s => s.DeleteAsync(new AgentKey("conv-1")), Times.Once);
        logger.Verify(l => l.Log(
            LogLevel.Warning,
            It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => $"{state}".Contains("conv-1")),
            It.IsAny<Exception?>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }
}