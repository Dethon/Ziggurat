using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.Metrics;
using Microsoft.Extensions.Logging;

namespace Domain.Monitor;

// A turn refused before it ran: reported on the errors feed under the household it was believed for, and,
// for a person waiting, answered the way a failed turn ends (Error, then StreamComplete) so no channel
// waits on a turn that will never run. A fire has nobody waiting; the feed is where it is told.
internal sealed class TurnRefusals(IMetricsPublisher metricsPublisher, ILogger logger)
{
    public async Task RefuseByStandingAsync(
        IChannelConnection channel, ChannelMessage message, StandingRefusal refusal, CancellationToken ct)
    {
        var (errorType, why, answer) = refusal switch
        {
            StandingRefusal.Suspended =>
                (ChatMonitor.HouseholdSuspendedErrorType, $"household {refusal.HouseholdId} is suspended", RefusalAnswers.Suspended),
            StandingRefusal.Disabled { Account: var account } =>
                (ChatMonitor.AccountDisabledErrorType, $"account {account.UserId} is disabled", RefusalAnswers.Disabled),
            StandingRefusal.SugaryOff =>
                (ChatMonitor.FeatureOffErrorType, $"household {refusal.HouseholdId} turned Sugary off", RefusalAnswers.SugaryOff),
            StandingRefusal.AppsOff =>
                (ChatMonitor.FeatureOffErrorType, $"household {refusal.HouseholdId} has no built apps", RefusalAnswers.AppsOff),
            StandingRefusal.AppAgentGone { AgentId: var agentId } =>
                (ChatMonitor.AgentNotFoundErrorType, $"household {refusal.HouseholdId} has no agent {agentId}",
                    RefusalAnswers.AgentGone(agentId)),
            _ => (ChatMonitor.StandingUnreadableErrorType,
                $"whether household {refusal.HouseholdId} lets it through could not be read", RefusalAnswers.Unchecked)
        };
        var what = message.Origin is null ? "turn" : $"{message.Origin.Kind} fire";
        // A suspended household's crons keep firing until the operator resumes it: not a fault.
        logger.Log(refusal is StandingRefusal.Suspended or StandingRefusal.SugaryOff or StandingRefusal.AppsOff
                ? LogLevel.Information
                : LogLevel.Warning,
            "Refused a {What} on {ChannelId} for conversation {ConversationId}: {Why}",
            what, channel.ChannelId, message.ConversationId, why);
        metricsPublisher.ForHousehold(refusal.HouseholdId).Publish(new ErrorEvent
        {
            Service = "agent",
            ErrorType = errorType,
            Message = $"A {what} on {channel.ChannelId} for conversation {message.ConversationId} was refused: {why}"
        });

        if (message.Origin is null)
        {
            await AnswerRefusedAsync(channel, message, answer, ct);
        }
    }

    // An assertion not believed. Counted under the household whose own server sent it, if one did:
    // nothing else about it is believed.
    public async Task RefuseUnbelievedAsync(
        IChannelConnection channel, ChannelMessage message, string reason, CancellationToken ct)
    {
        logger.LogWarning(
            "Refused a turn on {ChannelId} for conversation {ConversationId}: its assertion was not believed ({Reason})",
            channel.ChannelId, message.ConversationId, reason);
        metricsPublisher.ForHousehold(HouseholdChannels.HouseholdOf(channel).HouseholdId).Publish(new ErrorEvent
        {
            Service = "agent",
            ErrorType = ChatMonitor.AssertionRefusedErrorType,
            Message = $"A turn on {channel.ChannelId} for conversation {message.ConversationId} was refused: {reason}"
        });

        await AnswerRefusedAsync(channel, message, RefusalAnswers.NotVerified, ct);
    }

    public async Task RefuseWithoutKeyAsync(
        IChannelConnection channel, ChannelMessage message, string householdId, CancellationToken ct)
    {
        logger.LogWarning(
            "Refused a turn on {ChannelId} for conversation {ConversationId}: household {Household} has set no OpenRouter key",
            channel.ChannelId, message.ConversationId, householdId);
        metricsPublisher.ForHousehold(householdId).Publish(new ErrorEvent
        {
            Service = "agent",
            ErrorType = ChatMonitor.HouseholdWithoutKeyErrorType,
            Message = $"A turn on {channel.ChannelId} for conversation {message.ConversationId} was refused: " +
                      $"household {householdId} has set no OpenRouter key"
        });

        if (message.Origin is null)
        {
            await AnswerRefusedAsync(channel, message, RefusalAnswers.WithoutKey, ct);
        }
    }

    public async Task RefuseWithoutAgentAsync(
        IChannelConnection channel, ChannelMessage message, AgentNotFoundException refusal, CancellationToken ct)
    {
        logger.LogWarning(
            "Refused a turn on {ChannelId} for conversation {ConversationId}: household {Household} has no agent {AgentId}",
            channel.ChannelId, message.ConversationId, refusal.HouseholdId ?? "home", refusal.AgentId);
        metricsPublisher.ForHousehold(refusal.HouseholdId).Publish(new ErrorEvent
        {
            Service = "agent",
            ErrorType = ChatMonitor.AgentNotFoundErrorType,
            Message = $"A turn on {channel.ChannelId} for conversation {message.ConversationId} named agent {refusal.AgentId}, which household {refusal.HouseholdId ?? "home"} does not have"
        });
        if (WithoutAgentAnswer(channel, message, refusal) is { } answer)
        {
            await AnswerRefusedAsync(channel, message, answer, ct);
        }
    }

    // A satellite is told nobody answers there, and a built app's ask names the agent it asked (the apps
    // server waits on the turn); every other channel gets no answer.
    public static string? WithoutAgentAnswer(IChannelConnection channel, ChannelMessage message, AgentNotFoundException refusal) =>
        message.Origin is not null ? null
        : message.AppTurn is not null ? RefusalAnswers.AgentGone(refusal.AgentId ?? "")
        : channel.AttachOnly ? RefusalAnswers.NoVoiceAgent
        : null;

    public async Task AnswerRefusedAsync(
        IChannelConnection channel, ChannelMessage message, string answer, CancellationToken ct)
    {
        var turnKey = message.TurnKey ?? TurnKey.Mint();
        try
        {
            await channel.SendReplyAsync(new SendReplyParams
            {
                ConversationId = message.ConversationId,
                Content = answer,
                ContentType = ReplyContentType.Error,
                IsComplete = false,
                TurnKey = turnKey
            }, ct);
            await channel.SendReplyAsync(new SendReplyParams
            {
                ConversationId = message.ConversationId,
                Content = string.Empty,
                ContentType = ReplyContentType.StreamComplete,
                IsComplete = true,
                TurnKey = turnKey
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Telling {ChannelId} its turn was refused failed", channel.ChannelId);
        }
    }
}