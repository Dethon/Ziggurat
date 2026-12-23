using Domain.Contracts;
using Infrastructure.Agents;
using Infrastructure.Metrics;
using Microsoft.Extensions.AI;
using Moq;

namespace Tests.Unit.Infrastructure.Agents;

public class McpAgentDisposalTests
{
    // A client is built for its agent alone, and may hold a socket open for the agent's conversation.
    [Fact]
    public async Task AnAgentsEnd_IsItsChatClients()
    {
        var chatClient = new Mock<IChatClient>();
        var agent = new McpAgent(
            TestAgentSpec.Default, chatClient.Object, new Mock<IThreadStateStore>().Object, NoOpMetricsPublisher.Instance, TimeProvider.System, [], []);

        await agent.DisposeAsync();
        await agent.DisposeAsync();

        chatClient.Verify(c => c.Dispose(), Times.Once);
    }
}