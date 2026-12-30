using Infrastructure.Clients.Channels;
using Mcp.Hosting;

namespace Tests.Integration.Fixtures;

internal static class AgentArrival
{
    // An agent dialled at a channel server, until its first poll lands, which it does on its own schedule and
    // before which nothing sent reaches it. Told by the server's own word of it: asked instead whether anybody
    // is listening, it answers for the agent before, whose last poll is live for a while after it went, and
    // what it was asked with went to that one.
    public static async Task ConnectAndPollAsync(
        this McpChannelConnection agent, string endpoint, ChannelNotificationEmitter emitter)
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void onArrived(string? agent) => arrived.TrySetResult();
        emitter.AgentArrived += onArrived;
        try
        {
            await agent.ConnectAsync(endpoint, CancellationToken.None);
            await Eventually.Until(() => arrived.Task.IsCompleted, "the agent to be polling");
        }
        finally
        {
            emitter.AgentArrived -= onArrived;
        }
    }
}