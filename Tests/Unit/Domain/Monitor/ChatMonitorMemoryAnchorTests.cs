using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Monitor;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;

namespace Tests.Unit.Domain.Monitor;

// The memory anchor is the persisted message count read while the turn is being built, and it
// is correct only because recall runs before the agent is handed the turn. Move the recall call
// after the run and the extraction window would take the current message out of the persisted
// history AND append the fallback copy, handing the extractor the same turn twice with the real
// one labelled as context. This is the only seam that can see that ordering.
public class ChatMonitorMemoryAnchorTests
{
    [Fact]
    public async Task Monitor_RecallHook_IsHandedAPersistedCountExcludingTheTurnBeingBuilt()
    {
        var agent = MonitorTestMocks.CreateAgent();
        // The hook counts what the thread it is handed has persisted — the same read the real
        // recall makes. The fake agent persists each turn onto the thread as part of running
        // it, so a recall that ran after the run would see its own turn in the count.
        var recall = new RecordingRecallHook();
        var channel = MonitorTestMocks.CreateChannel(
            messages:
            [
                MonitorTestMocks.CreateChannelMessage(content: "first"),
                MonitorTestMocks.CreateChannelMessage(content: "second")
            ]);

        var monitor = new ChatMonitor(
            [channel],
            MonitorTestMocks.CreateAgentFactory(agent),
            MonitorTestMocks.CreateThreadResolver(),
            new Mock<IMetricsPublisher>().Object,
            recall,
            Mock.Of<ILogger<ChatMonitor>>(),
            TestAssertions.Verifier());

        await monitor.Monitor(CancellationToken.None);

        recall.Captures.ShouldBe([("first", 0), ("second", 1)]);
    }

    // What a turn said is extracted once the turn worked: one refused — the household's key, its
    // credit, a model error — would be extracted on the same refused key and only fill the errors
    // feed, and its retry is extracted in its place. One that went on past an error worked.
    [Theory]
    [InlineData("worked", 1)]
    [InlineData("went on past an error", 1)]
    [InlineData("failed", 0)]
    public async Task Monitor_QueuesATurnsExtraction_OnlyWhenTheTurnWorked(string turn, int queued)
    {
        var agent = turn switch
        {
            "failed" => new FakeAiAgent { ExceptionToThrow = new InvalidOperationException("OpenRouter refused the key") },
            "worked" => MonitorTestMocks.CreateAgent(),
            _ => new FakeAiAgent
            {
                UpdatesToYield = [new AgentResponseUpdate { Contents = [TemporaryError.After("c1", new ErrorContent("overloaded")), new TextContent("Done.")] }]
            }
        };
        var recall = new RecordingRecallHook();
        var channel = MonitorTestMocks.CreateChannel(messages: [MonitorTestMocks.CreateChannelMessage(content: "first")]);
        var monitor = new ChatMonitor(
            [channel],
            MonitorTestMocks.CreateAgentFactory(agent),
            MonitorTestMocks.CreateThreadResolver(),
            new Mock<IMetricsPublisher>().Object,
            recall,
            Mock.Of<ILogger<ChatMonitor>>(),
            TestAssertions.Verifier());

        await monitor.Monitor(CancellationToken.None);

        recall.Extracted.ShouldBe(queued);
    }

    private sealed class RecordingRecallHook : IMemoryRecallHook
    {
        public List<(string Text, int PersistedCount)> Captures { get; } = [];

        public int Extracted;

        public Task<MemoryExtraction?> EnrichAsync(
            ChatMessage message,
            Account? account,
            string? conversationId,
            string? agentId,
            AgentSession thread,
            CancellationToken ct)
        {
            var persisted = ((FakeAiAgent.FakeAgentThread)thread).PersistedMessages;
            Captures.Add((message.Text, persisted.Count));
            return Task.FromResult<MemoryExtraction?>(_ =>
            {
                Interlocked.Increment(ref Extracted);
                return ValueTask.CompletedTask;
            });
        }
    }
}