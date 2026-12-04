using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Household;
using Domain.Security;
using Moq;

namespace Tests.Unit.Domain;

internal static class MonitorTestMocks
{
    // The household a guest's assertion names when a test's message names no account.
    public const string GuestHousehold = "home";

    // The agent's check on a person's turn, over the accounts test key every fake channel signs with.
    public static AssertionVerifier Assertions { get; } = TestAssertions.Verifier();

    public static ChannelMessage CreateChannelMessage(
        string conversationId = "conv-1",
        string content = "Hello",
        string sender = "test",
        string channelId = "test-channel",
        string? agentId = null)
    {
        return new ChannelMessage
        {
            ConversationId = conversationId,
            Content = content,
            Sender = sender,
            ChannelId = channelId,
            AgentId = agentId
        };
    }

    public static FakeChannelConnection CreateChannel(string channelId = "test-channel", params ChannelMessage[] messages)
    {
        var channel = new FakeChannelConnection { ChannelId = channelId };
        foreach (var msg in messages)
        {
            channel.WriteMessage(msg);
        }
        channel.Complete();
        return channel;
    }

    public static FakeAiAgent CreateAgent()
    {
        return new FakeAiAgent();
    }

    public static FakeAgentFactory CreateAgentFactory(FakeAiAgent agent)
    {
        return new FakeAgentFactory(agent);
    }

    public static ChatThreadResolver CreateThreadResolver()
    {
        return new ChatThreadResolver();
    }

    // The one named is suspended from its `from`th asking on (counted from 1), so a household can be
    // suspended between two of its messages; every other household runs.
    public static IAgentDefinitionProvider Households(string suspended, int from = 1, FeaturesSection? features = null)
    {
        var asked = 0;
        var provider = new Mock<IAgentDefinitionProvider>();
        provider
            .Setup(p => p.ForHouseholdAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? household, CancellationToken _) => new HouseholdAgents
            {
                HouseholdId = household,
                Agents = [],
                Configuration = new AgentHouseholdConfig(
                    household ?? "home", household is null, new HouseholdSettings { Name = "Casa", TimeZone = "UTC" },
                    new AgentsSection(), features ?? new FeaturesSection(),
                    new SpacesSection(), null,
                    Suspended: household == suspended && Interlocked.Increment(ref asked) >= from)
            });
        return provider.Object;
    }

    // The households' agents as the agent reads them while the accounts service cannot answer.
    public static IAgentDefinitionProvider UnreadableHouseholds()
    {
        var provider = new Mock<IAgentDefinitionProvider>();
        provider
            .Setup(p => p.ForHouseholdAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("the accounts service is down"));
        return provider.Object;
    }
}