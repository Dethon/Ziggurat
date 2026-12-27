using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Extensions;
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
            agentKey.ConversationId, unsettled.Count, unstarted.Count, drawn.Count, _stopped);
        unstarted.Except(drawn).ToList().ForEach(t => LogDroppedTurn(logger, t.Message));
        // A stopped turn the history never kept and the page did not draw is named: nothing else would tell.
        // A clear's turn goes with the conversation it discards.
        unsettled.Except(drawn).Where(_ => _stopped).ToList().ForEach(t => logger.LogWarning(
            "Group teardown dropped a stopped turn the history never kept for conversation {ConversationId} and agent {AgentId}",
            t.Message.ConversationId, t.Message.AgentId));
        if (drawn.Count == 0)
        {
            return;
        }

        // The stop may have come before the first message was taken, with nothing built yet.
        if ((_state ?? await EstablishedToKeepAsync(drawn[0])) is not { } state)
        {
            LogDroppedTurns(drawn);
            return;
        }

        await KeepUnansweredAsync(state, drawn, new TurnEnding.Stopped());
    }

    // Messages no run took, kept as a turn that ended so is.
    private async Task KeepUnansweredAsync(GroupState state, IReadOnlyList<AdmittedTurn> turns, TurnEnding ending)
    {
        try
        {
            await state.Agent.KeepUnansweredAsync(state.Thread, [.. turns.Select(PersonsMessageOf)], ending);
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
        _drawnBefore is { } before && turn.Order < before && turn.Channel.ChannelId == _stoppedOn
        && turn.Message is { Origin: null, Continuation: false, RerunOf: null } && !IsReturned(turn);

    // What a stopped turn is where nothing of it is kept.
    private TurnEnding? LetGoOf(AdmittedTurn turn) =>
        IsCleared ? new TurnEnding.Cleared() : IsReturned(turn) ? new TurnEnding.HandedBack() : null;

    // Built as the first turn would have, only to keep what it said; the warmup the stop cancelled is observed.
    private async Task<GroupState?> EstablishedToKeepAsync(AdmittedTurn first)
    {
        try
        {
            var state = await EnsureEstablishedAsync(first);
            await ObserveAbandonedWarmupAsync();
            return state;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Building conversation {ConversationId} to keep its stopped message(s) failed",
                agentKey.ConversationId);
            return null;
        }
    }

    // A summary ask no run took is kept as one: as words, the page would offer to continue it.
    private static ChatMessage PersonsMessageOf(AdmittedTurn turn)
    {
        var message = PersonsMessage(turn.Message, [], turn.Identity, HouseholdChannels.HouseholdOf(turn.Channel).HouseholdId);
        if (AsksForASummary(turn.Message))
        {
            message.MarkCompaction();
        }

        return message;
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

    private void LogDroppedTurns(IEnumerable<AdmittedTurn> dropped) =>
        dropped.ToList().ForEach(turn => LogDroppedTurn(logger, turn.Message));

    // A turn that could not be set up, its first message answered with `told` (or not at all). Steers the
    // channel drew are on the person's page, so they are kept marked failed, as a failed turn is. The
    // channel holds a place for every drawn steer until its key ends, so each past the first is ended here,
    // once, or the queue behind them waits for good.
    private async Task EndUnsetUpAsync(IReadOnlyList<AdmittedTurn> together, string? told)
    {
        if (together[0].Message.Steer && told is not null && _state is { } state && !IsCleared)
        {
            await KeepUnansweredAsync(state, together, new TurnEnding.Failed(told));
        }

        foreach (var joined in together.Skip(1))
        {
            await EndTurnKeyAsync(joined);
        }
    }

    private async Task EndTurnKeyAsync(AdmittedTurn turn)
    {
        try
        {
            await turn.Channel.SendReplyAsync(new SendReplyParams
            {
                ConversationId = turn.Message.ConversationId,
                Content = string.Empty,
                ContentType = ReplyContentType.StreamComplete,
                IsComplete = true,
                TurnKey = turn.Message.TurnKey
            }, _groupCt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Ending a steer's turn on {ChannelId} failed", turn.Channel.ChannelId);
        }
    }

    internal static void LogDroppedTurn(ILogger logger, ChannelMessage message)
    {
        logger.LogWarning(
            "Group teardown dropped a queued turn for conversation {ConversationId} and agent {AgentId}",
            message.ConversationId, message.AgentId);
    }
}