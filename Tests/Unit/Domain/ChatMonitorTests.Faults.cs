using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.Monitor;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain;

public partial class ChatMonitorTests
{
    [Fact]
    public async Task Monitor_AgentStreamThrows_PublishesErrorEvent()
    {
        var threadResolver = MonitorTestMocks.CreateThreadResolver();
        var message = MonitorTestMocks.CreateChannelMessage();
        var channel = MonitorTestMocks.CreateChannel(messages: message);
        var fakeAgent = new FakeAiAgent { ExceptionToThrow = new HttpRequestException("422 Unprocessable Entity") };
        var agentFactory = MonitorTestMocks.CreateAgentFactory(fakeAgent);
        var logger = new Mock<ILogger<ChatMonitor>>();
        var metricsPublisher = new Mock<IMetricsPublisher>();

        var monitor = new ChatMonitor(
            [channel],
            agentFactory,
            threadResolver,
            metricsPublisher.Object,
            null,
            logger.Object,
            TestAssertions.Verifier());

        await monitor.Monitor(CancellationToken.None);

        metricsPublisher.Verify(p => p.Publish(
            It.Is<ErrorEvent>(e =>
                e.Service == "agent" &&
                e.ErrorType == nameof(HttpRequestException) &&
                e.Message.Contains("422 Unprocessable Entity"))), Times.Once);
    }

    [Fact]
    public async Task Monitor_ClearWhenPersistedDeleteFails_LogsTheFailureAndStillEndsTheGroup()
    {
        // The persisted thread survives the failed delete and returns on the next message; this log
        // line is the only trace of that.
        var stateStore = new Mock<IThreadStateStore>();
        stateStore.Setup(s => s.DeleteAsync(It.IsAny<AgentKey>()))
            .ThrowsAsync(new HttpRequestException("state store down"));
        var threadResolver = new ChatThreadResolver(stateStore.Object);
        var context = threadResolver.Resolve(new AgentKey("conv-1"));
        var channel = MonitorTestMocks.CreateChannel(
            messages: MonitorTestMocks.CreateChannelMessage(conversationId: "conv-1", content: "/clear"));
        var logger = new Mock<ILogger<ChatMonitor>>();

        var monitor = new ChatMonitor(
            [channel],
            MonitorTestMocks.CreateAgentFactory(MonitorTestMocks.CreateAgent()),
            threadResolver,
            new Mock<IMetricsPublisher>().Object,
            null,
            logger.Object,
            TestAssertions.Verifier());

        await monitor.Monitor(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        context.Cts.IsCancellationRequested.ShouldBeTrue();
        logger.Verify(l => l.Log(
            LogLevel.Error,
            It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => $"{state}".Contains("conv-1")),
            It.IsAny<HttpRequestException>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Fact]
    public async Task Monitor_CancelDuringTurnSetup_SurfacesAWarmupFault()
    {
        // /cancel lands while setup is blocked in memory recall; the fire-and-forget warmup had already
        // failed for a real reason, which must be logged rather than go unobserved.
        var channel = new FakeChannelConnection();
        var fakeAgent = new FakeAiAgent { WarmupExceptionToThrow = new HttpRequestException("MCP connect failed") };
        var recallHook = new Mock<IMemoryRecallHook>();
        recallHook
            .Setup(h => h.EnrichAsync(It.IsAny<ChatMessage>(), It.IsAny<Account?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<AgentSession>(), It.IsAny<CancellationToken>()))
            .Returns(async (ChatMessage _, Account? _, string? _, string? _, AgentSession _, CancellationToken ct) =>
            {
                channel.WriteMessage(MonitorTestMocks.CreateChannelMessage(content: "/cancel"));
                channel.Complete();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return (MemoryExtraction?)null;
            });
        var logger = new Mock<ILogger<ChatMonitor>>();

        var monitor = new ChatMonitor(
            [channel],
            MonitorTestMocks.CreateAgentFactory(fakeAgent),
            MonitorTestMocks.CreateThreadResolver(),
            new Mock<IMetricsPublisher>().Object,
            recallHook.Object,
            logger.Object,
            TestAssertions.Verifier());

        channel.WriteMessage(MonitorTestMocks.CreateChannelMessage());
        await monitor.Monitor(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        logger.Verify(l => l.Log(
            LogLevel.Error,
            It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => $"{state}".Contains("conv-1")),
            It.IsAny<HttpRequestException>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Fact]
    public async Task Monitor_TurnSetupFailsAfterWarmupStarted_SurfacesTheWarmupFaultToo()
    {
        // Setup's own failure (recall down) is logged anyway; the warmup's distinct one must be too.
        var fakeAgent = new FakeAiAgent { WarmupExceptionToThrow = new HttpRequestException("MCP connect failed") };
        var recallHook = new Mock<IMemoryRecallHook>();
        recallHook
            .Setup(h => h.EnrichAsync(It.IsAny<ChatMessage>(), It.IsAny<Account?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<AgentSession>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("recall down"));
        var channel = MonitorTestMocks.CreateChannel(messages: MonitorTestMocks.CreateChannelMessage());
        var logger = new Mock<ILogger<ChatMonitor>>();

        var monitor = new ChatMonitor(
            [channel],
            MonitorTestMocks.CreateAgentFactory(fakeAgent),
            MonitorTestMocks.CreateThreadResolver(),
            new Mock<IMetricsPublisher>().Object,
            recallHook.Object,
            logger.Object,
            TestAssertions.Verifier());

        await monitor.Monitor(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        logger.Verify(l => l.Log(
            LogLevel.Error,
            It.IsAny<EventId>(),
            It.IsAny<It.IsAnyType>(),
            It.IsAny<InvalidOperationException>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
        logger.Verify(l => l.Log(
            LogLevel.Error,
            It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => $"{state}".Contains("conv-1")),
            It.IsAny<HttpRequestException>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }
}