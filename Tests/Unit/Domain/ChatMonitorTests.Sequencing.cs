using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Monitor;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain;

public partial class ChatMonitorTests
{
    // The trade in one place: turns within a conversation serialise, while conversations and delivery
    // fan-out stay concurrent.
    [Fact]
    public async Task Monitor_TwoMessagesInOneConversation_RunsTurnsSequentially()
    {
        // Each turn takes time, so overlapping turns would interleave run/run-complete.
        var channel = MonitorTestMocks.CreateChannel(
            messages:
            [
                MonitorTestMocks.CreateChannelMessage(content: "first"),
                MonitorTestMocks.CreateChannelMessage(content: "second")
            ]);
        var fakeAgent = new FakeAiAgent { TurnDelay = TimeSpan.FromMilliseconds(100) };

        var monitor = new ChatMonitor(
            [channel],
            MonitorTestMocks.CreateAgentFactory(fakeAgent),
            MonitorTestMocks.CreateThreadResolver(),
            new Mock<IMetricsPublisher>().Object,
            null,
            Mock.Of<ILogger<ChatMonitor>>(),
            TestAssertions.Verifier());

        await monitor.Monitor(CancellationToken.None);

        fakeAgent.Events.ToArray()
            .ShouldBe(["warmup", "run", "run-complete", "run", "run-complete"]);
    }

    [Fact]
    public async Task Monitor_TurnQueuedBehindARunningTurn_RunsAfterIt()
    {
        var channel = new FakeChannelConnection();
        channel.WriteMessage(MonitorTestMocks.CreateChannelMessage(content: "first"));
        var wroteSecond = 0;
        var fakeAgent = new FakeAiAgent
        {
            TurnGate = _ =>
            {
                if (Interlocked.Exchange(ref wroteSecond, 1) == 0)
                {
                    channel.WriteMessage(MonitorTestMocks.CreateChannelMessage(content: "second"));
                    channel.Complete();
                }

                return Task.CompletedTask;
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

        fakeAgent.Events.ToArray()
            .ShouldBe(["warmup", "run", "run-complete", "run", "run-complete"]);
        fakeAgent.ReceivedMessages.SelectMany(m => m).Select(m => m.Text)
            .ShouldBe(["first", "second"]);
    }

    [Fact]
    public async Task Monitor_MessagesInDifferentConversations_RunTurnsConcurrently()
    {
        // Both turns block until both have started: serialised conversations would leave the first waiting.
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var timedOut = false;
        var fakeAgent = new FakeAiAgent
        {
            TurnGate = async _ =>
            {
                if (Interlocked.Increment(ref started) >= 2)
                {
                    bothStarted.TrySetResult();
                }

                try
                {
                    await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch (TimeoutException)
                {
                    timedOut = true;
                }
            }
        };
        var channel1 = MonitorTestMocks.CreateChannel(
            "ch-1", MonitorTestMocks.CreateChannelMessage(conversationId: "conv-1", channelId: "ch-1"));
        var channel2 = MonitorTestMocks.CreateChannel(
            "ch-2", MonitorTestMocks.CreateChannelMessage(conversationId: "conv-2", channelId: "ch-2"));

        var monitor = new ChatMonitor(
            [channel1, channel2],
            MonitorTestMocks.CreateAgentFactory(fakeAgent),
            MonitorTestMocks.CreateThreadResolver(),
            new Mock<IMetricsPublisher>().Object,
            null,
            Mock.Of<ILogger<ChatMonitor>>(),
            TestAssertions.Verifier());

        await monitor.Monitor(CancellationToken.None);

        timedOut.ShouldBeFalse();
    }

    [Fact]
    public async Task Monitor_MultiTargetFanOut_DeliversToTargetsConcurrently()
    {
        // Both targets block until both are called: sequential delivery times out target A, which then
        // misses the reply.
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        Func<Task> gate = async () =>
        {
            if (Interlocked.Increment(ref started) >= 2)
            {
                bothStarted.TrySetResult();
            }

            await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        };
        var targetA = new FakeChannelConnection { ChannelId = "signalr", ConversationIdToReturn = "conv-a", ReplyGate = gate };
        var targetB = new FakeChannelConnection { ChannelId = "telegram", ConversationIdToReturn = "conv-b", ReplyGate = gate };
        var origin = new FakeChannelConnection { ChannelId = "scheduling" };
        origin.WriteMessage(new ChannelMessage
        {
            ConversationId = "fire-1",
            Content = "scheduled prompt",
            Sender = "scheduler",
            ChannelId = "scheduling",
            ReplyTo = [new ReplyTarget("signalr", null), new ReplyTarget("telegram", null)]
        });
        origin.Complete();
        targetA.Complete();
        targetB.Complete();
        var fakeAgent = MonitorTestMocks.CreateAgent();

        var monitor = new ChatMonitor(
            [origin, targetA, targetB],
            MonitorTestMocks.CreateAgentFactory(fakeAgent),
            MonitorTestMocks.CreateThreadResolver(),
            new Mock<IMetricsPublisher>().Object,
            null,
            Mock.Of<ILogger<ChatMonitor>>(),
            TestAssertions.Verifier());

        await monitor.Monitor(CancellationToken.None);

        targetA.SentReplies.ShouldContain(r => r.ContentType == ReplyContentType.StreamComplete);
        targetB.SentReplies.ShouldContain(r => r.ContentType == ReplyContentType.StreamComplete);
    }
}