using Domain.Contracts;
using Domain.Exceptions;
using Microsoft.Extensions.Logging;

namespace Domain.Conversations;

// The turns an agent was running as its process died, kept by the next one as turns that failed: the person's words
// with a Retry, or what was said and done up to the last tool's result, which a Continue goes on from.
public sealed class LostTurns(ITurnJournal journal, IThreadStateStore store, TimeProvider time, ILogger<LostTurns> logger)
{
    public async Task KeepAsync()
    {
        // One after another: a turn is a read and a write of its line, and there are as many as were running at once.
        foreach (var turn in await journal.LeftAsync())
        {
            try
            {
                await KeepAsync(turn);
            }
            catch (Exception ex)
            {
                // Left where it is, for the next start.
                logger.LogError(ex, "A turn of {History} the agent died in could not be kept", turn.Key);
            }
        }
    }

    private async Task KeepAsync(JournaledTurn lost)
    {
        var line = await store.GetMessagesAsync(lost.Key) ?? [];
        if (!lost.IsOn(line) && !lost.OutlivedIts(line))
        {
            await store.KeepTurnAsync(
                lost.Key, lost.On(line), new TurnEnding.Failed(TurnFailure.AgentRestarted), lost.Progress.Added, time.GetUtcNow());
            logger.LogWarning("The agent died in a turn of {History}, which is kept as far as it got", lost.Key);
        }

        await store.ClearTurnInFlightAsync(lost.Key);
        await journal.ForgetAsync(lost.Key);
    }
}