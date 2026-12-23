using Domain.Contracts;
using Domain.DTOs.Metrics;
using Infrastructure.Agents.ChatClients;
using Microsoft.Extensions.AI;
using Moq;
using Shouldly;
using static Tests.Unit.Infrastructure.Agents.ChatClients.ScriptedResponses;

namespace Tests.Unit.Infrastructure.Agents.ChatClients;

// OpenAI ends an answer that ran out of room with an event of its own (response.incomplete), of which the
// adapter says neither why it ended nor what it cost.
public class OpenRouterChatClientCutShortTests
{
    [Fact]
    public async Task AnAnswerThatRanOutOfRoom_SaysSo_AndIsBilled()
    {
        List<MetricEvent> told = [];
        var publisher = new Mock<IMetricsPublisher>();
        publisher.Setup(p => p.Publish(It.IsAny<MetricEvent>())).Callback<MetricEvent>(told.Add);
        using var client = new OpenRouterChatClient(
            "http://openrouter.test/api/v1", "or-key", "openai/gpt-6.3-astra", metricsPublisher: publisher.Object,
            transportHandler: new ScriptedResponses(Whole(Word("Half of"), CutShort())));

        var answer = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "tell me")]);

        answer.Text.ShouldBe("Half of");
        answer.FinishReason.ShouldBe(ChatFinishReason.Length);
        var billed = told.OfType<TokenUsageEvent>().ShouldHaveSingleItem();
        (billed.InputTokens, billed.OutputTokens, billed.Cost).ShouldBe((18, 2, 0.5m));
    }
}