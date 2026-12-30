using Domain.DTOs.Channel;
using Domain.Exceptions;
using Mcp.Hosting;

namespace McpChannelSignalR.Services;

// Ends the replies an agent was writing as its process died, once the next one polls: nobody else is left to, and a page
// waits on its stream for as long as it is there. That agent kept each turn as a failed one before it dialled here
// (LostTurnsKeeping), so a page that reads the conversation as its stream ends finds it.
public sealed class LostReplies(
    StreamService streams,
    ChannelNotificationEmitter emitter,
    QueueNews news,
    ApprovalService approvals,
    ILogger<LostReplies> logger) : IHostedService
{
    private string? _agent;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        emitter.AgentArrived += Arrived;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        emitter.AgentArrived -= Arrived;
        return Task.CompletedTask;
    }

    // One back after a gap still runs its turns, and the first since this hub began finds no stream here. Inside its
    // poll, which a fault must not fail.
    private void Arrived(string? agent)
    {
        if (Interlocked.Exchange(ref _agent, agent) is not { } before || before == agent)
        {
            return;
        }

        try
        {
            var lost = streams.EndLost(
                TurnFailure.AgentRestarted,
                () => emitter.Waiting().Where(m => !m.Steer).Select(m => m.ConversationId).ToHashSet(),
                reply => emitter.EmitCancelAsync(reply.Session.CancelOf(reply.HandedBack)));
            _ = Task.WhenAll(lost.Select(TellAsync));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The replies the last agent was writing could not be ended");
        }
    }

    private async Task TellAsync(LostReply reply)
    {
        logger.LogWarning(
            "The agent died in the reply on topic {TopicId}, which is ended: {Count} handed back", reply.TopicId, reply.HandedBack.Count);
        await news.TellHandedBackOrLogAsync(reply.HandedBack);
        try
        {
            await approvals.CallOffForTopicAsync(reply.TopicId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "What the lost reply on topic {TopicId} asked could not be taken down", reply.TopicId);
        }
    }
}