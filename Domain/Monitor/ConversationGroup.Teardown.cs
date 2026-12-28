using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Domain.Monitor;

// What a group that ends early keeps, answers and drops.
internal sealed partial class ConversationGroup
{
    // What a stop drew and the group never ran is on the person's page: kept as a stopped turn with no
    // answer, in order, and never run. Anything else that waited is dropped.
    private async Task KeepDrawnAsync(IReadOnlyList<AdmittedTurn> unstarted, IReadOnlyList<AdmittedTurn> unsettled)
    {
        var drawn = IsCleared ? [] : unsettled.Concat(unstarted).Where(DrawnAtStop).ToList();
        logger.LogDebug(
            "Group of conversation {ConversationId} ends: {Unsettled} unsettled, {Unstarted} unstarted, {Drawn} drawn at the stop, stopped {Stopped}",
            agentKey.ConversationId, unsettled.Count, unstarted.Count, drawn.Count, _stoppedBy is not null);
        unstarted.Except(drawn).ToList().ForEach(t => LogDroppedTurn(logger, t.Message));
        // A stopped turn the history never kept and the page did not draw is named: nothing else would tell.
        // A clear's turn goes with the conversation it discards.
        unsettled.Except(drawn).Where(_ => _stoppedBy is not null).ToList().ForEach(t => logger.LogWarning(
            "Group teardown dropped a stopped turn the history never kept for conversation {ConversationId} and agent {AgentId}",
            t.Message.ConversationId, t.Message.AgentId));
        if (drawn.Count == 0)
        {
            return;
        }

        await KeepUnansweredAsync(drawn, new TurnEnding.Stopped());
    }

    // The word to whoever stopped it that the history holds what the stop cut, which nothing on the reply's stream can
    // say: it was closed as the stop was pressed. After the group's end, which the conversation's next turn waits for.
    private async Task SettleStopAsync()
    {
        if (_stoppedBy is not { } channel)
        {
            return;
        }

        try
        {
            await channel.SettleStopAsync(agentKey.ConversationId, agentKey.AgentId, _groupCt);
        }
        catch (Exception ex) when (!_groupCt.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Settling the stop of conversation {ConversationId} with {ChannelId} failed",
                agentKey.ConversationId, channel.ChannelId);
        }
    }

    // Messages no run took, kept as a turn that ended so is. A person's own always land in the group's conversation.
    private async Task KeepUnansweredAsync(IReadOnlyList<AdmittedTurn> turns, TurnEnding ending)
    {
        try
        {
            await threadResolver.KeepUnansweredAsync(agentKey, [.. turns.Select(PersonsMessageOf)], ending);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Keeping {Count} message(s) no run took ({Ending}) failed for conversation {ConversationId} and agent {AgentId}",
                turns.Count, ending.GetType().Name, agentKey.ConversationId, agentKey.AgentId);
        }
    }

    // A clear discarded the conversation, this group's turns with it.
    private bool IsCleared => _context is { IsCleared: true };

    // A person's own message the stop's channel sent before its cancel and did not hand back. Never a fire,
    // Continue's ask, a reroll (already held), nor another channel's, which that cancel says nothing about.
    private bool DrawnAtStop(AdmittedTurn turn) =>
        _drawnBefore is { } before && turn.Order < before && turn.Channel.ChannelId == _stoppedBy?.ChannelId
        && turn.Message is { Origin: null, Continuation: false, RerunOf: null } && !IsReturned(turn);

    // What a stopped turn is where nothing of it is kept.
    private TurnEnding? LetGoOf(AdmittedTurn turn) =>
        IsCleared ? new TurnEnding.Cleared() : IsReturned(turn) ? new TurnEnding.HandedBack() : null;

    private static ChatMessage PersonsMessageOf(AdmittedTurn turn) =>
        PersonsMessage.OfNoRun(
            turn.Message, turn.Identity, HouseholdChannels.HouseholdOf(turn.Channel).HouseholdId, DateTimeOffset.UtcNow);

    // A turn whose agent could not be set up ends its group. A fire has nobody waiting for it, so that it did not run
    // is said where its runs are recorded.
    private async Task EndNotSetUpAsync(AdmittedTurn x, IReadOnlyList<AdmittedTurn> together, string told)
    {
        await RefuseAsync(together, told);
        await RecordFireAsync(x.Message, HouseholdOf(x), durationMs: 0, told);
        await EndWhereShownAsync(x);
        await EndFailedSetupAsync();
    }

    // A failed setup ends the group, so the next message opens a fresh one.
    private async Task EndFailedSetupAsync()
    {
        CancelOwnContext();
        await ObserveAbandonedWarmupAsync();
    }

    // A setup that exits before waiting on the warmup leaves it unobserved. Its cancellation is just the
    // teardown; anything else is a real session failure that would otherwise die unobserved.
    private async Task ObserveAbandonedWarmupAsync()
    {
        if (_state is null)
        {
            return;
        }

        try
        {
            await _state.Warmup;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (!_warmupSurfaced)
        {
            logger.LogError(ex,
                "Session warmup failed for conversation {ConversationId} and agent {AgentId}",
                agentKey.ConversationId, agentKey.AgentId);
        }
        catch (Exception)
        {
            // Already reported as the turn's own setup failure.
        }
    }

    // A turn refused, or never set up, before it ran, its first message told why: kept first, as the failed turn it
    // is, so whoever looks once it was told finds it. Nobody typed a fire, and an app keeps its own asks. The
    // channel holds a place for every steer it drew until its key ends, so each past the first is ended here,
    // once, or the queue behind them waits for good.
    private async Task RefuseAsync(IReadOnlyList<AdmittedTurn> together, string told)
    {
        var first = together[0];
        if (first.Message is { Origin: null, AppTurn: null } && agentKey.AgentId is { Length: > 0 } && !IsCleared)
        {
            await KeepUnansweredAsync(together, new TurnEnding.Failed(told));
        }

        await TellRefusedAsync(first.Channel, first.Message, told);
        foreach (var joined in together.Skip(1))
        {
            await EndTurnKeyAsync(joined.Channel, joined.Message.ConversationId, joined.Message);
        }
    }

    // A turn that ended before it ran, on the channels showing it beside its own: each opened a stream for it as its
    // targets were resolved. Its own is told apart (RefuseAsync), and one that stopped it closed its stream then.
    private async Task EndWhereShownAsync(AdmittedTurn turn)
    {
        foreach (var target in _shownOn.Where(t => t.Channel != turn.Channel && t.Channel != _stoppedBy))
        {
            await EndTurnKeyAsync(target.Channel, target.ConversationId, turn.Message);
        }
    }

    private async Task EndTurnKeyAsync(IChannelConnection channel, string conversationId, ChannelMessage message)
    {
        try
        {
            await channel.SendReplyAsync(new SendReplyParams
            {
                ConversationId = conversationId,
                Content = string.Empty,
                ContentType = ReplyContentType.StreamComplete,
                IsComplete = true,
                TurnKey = message.TurnKey,
                AgentInitiated = message.Origin is not null
            }, _groupCt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Ending a turn that never ran on {ChannelId} failed", channel.ChannelId);
        }
    }

    internal static void LogDroppedTurn(ILogger logger, ChannelMessage message)
    {
        logger.LogWarning(
            "Group teardown dropped a queued turn for conversation {ConversationId} and agent {AgentId}",
            message.ConversationId, message.AgentId);
    }
}