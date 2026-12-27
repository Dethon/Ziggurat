using Domain.DTOs.WebChat;

namespace McpChannelSignalR.Services;

// Sends each queued message as the turn before it ends. A turn ends when the agent's send_reply
// finishes it, where there is no hub call and no connection in hand, so this is a collaborator of the
// stream service rather than a hub method: the stream service hands it each head it takes, and it
// sends the head from the snapshot taken as the message was queued. It depends on the stream service
// and never the other way round, so the two are not a cycle.
public sealed class QueueDispatcher(
    StreamService streamService,
    PersonTurns turns,
    QueueNews news,
    ILogger<QueueDispatcher> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(DispatchAllAsync(stoppingToken), TellAllAsync(stoppingToken));

    private async Task DispatchAllAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var turn in streamService.Dispatches.ReadAllAsync(stoppingToken))
            {
                // Each on its own: one topic's sender being vouched for holds up no other topic's.
                _ = DispatchAsync(turn);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    // A queue the stream service changed with no hub call in hand, told to the topic's pages. Each on its
    // own, as a dispatch is: the pages keep the later revision whichever lands last.
    private async Task TellAllAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var change in streamService.QueueChanges.ReadAllAsync(stoppingToken))
            {
                _ = news.TellOrLogAsync(change);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    // Vouched for afresh, then written, then sent. Vouched for before its turn starts, so a stop while the
    // accounts service answers returns it to its sender rather than leave it drawn on the stream and never sent. A
    // queued message runs whether or not its sender still has a page open, so nothing here is bound to one.
    private async Task DispatchAsync(QueuedTurn turn)
    {
        var (queued, stream) = turn;
        await news.TellOrLogAsync(queued.Sender);
        var vouching = await VouchingAsync(queued);
        if (await streamService.StartAsync(turn, () => turns.StartAsync(queued, vouching)) is not { } start)
        {
            return;
        }

        // Its sender's turn is running now, which the pages are told so its sender may steer it. And that the
        // stream started, which they may not have heard: a send refused after opening it tells nobody.
        await news.TellStartedOrLogAsync(queued.Sender, stream);
        await news.TellOrLogAsync(queued.Sender);
        // Kept outside the order to the agent, which every topic's stops and sends wait for.
        if (start.Refusal is { } refusal)
        {
            await turns.RefuseAsync(turn, start.DrawnAt, refusal);
        }
    }

    // A fault is a refusal too, or the turn it was given would hold the stream open for good.
    private async Task<Vouching> VouchingAsync(QueuedMessage queued)
    {
        try
        {
            return await turns.VouchingAsync(queued.Sender.UserId, queued.Sender.SessionId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Vouching for the sender of queued message {MessageId} in topic {TopicId} failed", queued.Id, queued.Sender.TopicId);
            return new NotVouched(TopicRefusals.NotSent);
        }
    }
}