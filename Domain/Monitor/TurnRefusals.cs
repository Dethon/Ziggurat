using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.Metrics;
using Microsoft.Extensions.Logging;

namespace Domain.Monitor;

// A turn refused before it ran: logged and reported on the errors feed under the household it was believed for,
// each answering what its person is told. AnswerAsync tells them the way a failed turn ends (Error, then
// StreamComplete), so no channel waits on a turn that will never run. A fire has nobody waiting; the feed is
// where it is told.
internal sealed class TurnRefusals(IMetricsPublisher metricsPublisher, ILogger logger)
{
    public string ByStanding(IChannelConnection channel, ChannelMessage message, StandingRefusal refusal)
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

        return answer;
    }

    // An assertion not believed. Counted under the household whose own server sent it, if one did:
    // nothing else about it is believed.
    public string Unbelieved(IChannelConnection channel, ChannelMessage message, string reason)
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

        return RefusalAnswers.NotVerified;
    }

    public string WithoutKey(IChannelConnection channel, ChannelMessage message, string householdId)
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

        return RefusalAnswers.WithoutKey;
    }

    // A built app's ask is told which agent it named; a satellite hears where one is picked to answer aloud.
    public string WithoutAgent(IChannelConnection channel, ChannelMessage message, AgentNotFoundException refusal)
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
        return message.AppTurn is not null ? RefusalAnswers.AgentGone(refusal.AgentId ?? "")
            : channel.AttachOnly ? RefusalAnswers.NoVoiceAgent
            : RefusalAnswers.NoAgent;
    }

    // Nobody's to fix from here: a store down, a setting that cannot be read. The person is told no more than that.
    public string NotSetUp(IChannelConnection channel, ChannelMessage message, string? householdId, Exception failure)
    {
        logger.LogError(failure,
            "Turn setup failed for conversation {ConversationId} and agent {AgentId}; ending the group",
            message.ConversationId, message.AgentId);
        metricsPublisher.ForHousehold(householdId).Publish(new ErrorEvent
        {
            Service = "agent",
            ErrorType = failure.GetType().Name,
            Message = $"A turn on {channel.ChannelId} for conversation {message.ConversationId} was refused. "
                      + $"The turn could not be set up: {failure.Message}"
        });
        return RefusalAnswers.SetupFailed;
    }

    public async Task AnswerAsync(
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