using Domain.Conversations;

namespace Agent.App;

// Keeps the turns the agent before this one died in, before this one runs any: no channel is dialled until every service
// has started (ChannelConnectionHost waits for ApplicationStarted), and one that is dialled ends the replies that agent
// was writing, whose pages then read them from the history.
public sealed class LostTurnsKeeping(LostTurns lost, ILogger<LostTurnsKeeping> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await lost.KeepAsync().WaitAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The turns the last agent died in could not be read; they are left for the next start");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}