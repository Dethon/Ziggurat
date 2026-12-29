using Domain.Agents;
using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics;
using Domain.Metrics;
using Domain.Security;
using Domain.Security.Signing;
using Microsoft.Extensions.Logging;

namespace Domain.Monitor;

// Who a message acts for, decided once as it arrives (never when its turn comes up: a turn queued behind
// a long one must not be refused for the wait). A person's turn acts for the account its assertion names;
// a fire for the person its delegation names, or nobody. Then its household is asked whether it lets it
// through. On the group token, not the pump's, so a /cancel behind it cannot drop it half-checked.
internal sealed partial class ConversationGroup
{
    private async Task<AdmittedTurn?> AdmitAsync((IChannelConnection Channel, ChannelMessage Message) arrived)
    {
        var believed = AppTurns.Believed(arrived.Channel, arrived.Message, logger);
        // From here every turn has its key, so what announces it, answers it and ends it all name the one. A channel
        // that must recognise its own answer (voice) minted its own before it sent the message.
        var x = arrived with { Message = believed with { TurnKey = believed.TurnKey ?? TurnKey.Mint() } };
        // Before the fire path: a fire sent on the apps channel would otherwise run with the agent's
        // persona, tools and memory.
        if (AppTurns.IsAppsEndpoint(x.Channel) && x.Message.AppTurn is null)
        {
            await TellRefusedAsync(x.Channel, x.Message, _refusals.Unbelieved(x.Channel, x.Message, TurnAdmission.NotAnAppTurn));
            return null;
        }

        if (x.Message.Origin is not null)
        {
            return await AdmitFireAsync(x.Channel, x.Message) is { } fire
                   && !await RefusedForAnotherHouseholdsConversationAsync(fire)
                ? fire
                : null;
        }

        switch (await PersonOfAsync(x.Channel, x.Message))
        {
            case TurnAdmission.Admitted { Identity.Account: null } when x.Message.AppTurn is not null:
                await TellRefusedAsync(x.Channel, x.Message, _refusals.Unbelieved(x.Channel, x.Message, TurnAdmission.NotAPerson));
                return null;
            case TurnAdmission.Admitted { Identity: var identity }:
                if (await RefusedForAnotherHouseholdAsync(x.Channel, x.Message, [identity.TenantId]))
                {
                    return null;
                }

                var named = x.Message.Principal ?? new Principal(x.Message.ChannelId, x.Message.Sender);
                var turn = new AdmittedTurn(
                    x.Channel, x.Message with { Principal = named with { Account = identity.Account } }, identity);
                // Before their standing: a turn refused for that is kept on the conversation, which must be theirs.
                if (await RefusedForAnotherHouseholdsConversationAsync(turn))
                {
                    return null;
                }

                turn = InTheMainChatsWorkspace(turn);
                if ((await StandingRefusalAsync([identity.TenantId], identity)
                     ?? await FeatureRefusalAsync(x.Channel.ChannelId, x.Message, identity.TenantId)) is not { } refusal)
                {
                    return turn;
                }

                var told = _refusals.ByStanding(x.Channel, x.Message, refusal);
                if (refusal is not StandingRefusal.Disabled)
                {
                    return turn with { Refusal = told };
                }

                await TellRefusedAsync(x.Channel, x.Message, told);
                return null;
            case TurnAdmission.Refused { Reason: var reason }:
                await TellRefusedAsync(x.Channel, x.Message, _refusals.Unbelieved(x.Channel, x.Message, reason));
                return null;
            default:
                throw new InvalidOperationException("An assertion was neither admitted nor refused.");
        }
    }

    // Told and kept nowhere: whoever sent it may not write in the conversation, or could not be shown to.
    private Task TellRefusedAsync(IChannelConnection channel, ChannelMessage message, string told) =>
        message.Origin is null ? _refusals.AnswerAsync(channel, message, told, _groupCt) : Task.CompletedTask;

    // Its assertion, or, for a built app's ask during `./check` alone, the agent's own call token
    // (AppTurns.Believed has already dropped a token anywhere else).
    private Task<TurnAdmission> PersonOfAsync(IChannelConnection channel, ChannelMessage message) =>
        AppViewerCredential.VerifyAsync(message.Assertion, message.CheckCallToken, channel.ChannelId, assertions, checks, _groupCt);

    // Nothing the fire's server stamped is believed: the principal is the delegation's person or nobody.
    // Its content is checked as it came, and only then framed with its server's report (FireReports).
    // The household the server keeps the object under is asked as well as the person's, so a suspended
    // household's or disabled member's fire starts nothing even as nobody.
    private async Task<AdmittedTurn?> AdmitFireAsync(IChannelConnection channel, ChannelMessage fire)
    {
        var admission = delegations is null
            ? new FireAdmission.Undelegated(null)
            : await delegations.VerifyFireAsync(fire, _groupCt);
        var person = admission is FireAdmission.Delegated { Identity: var delegated } ? delegated : null;
        if (await RefusedForAnotherHouseholdAsync(channel, fire, [fire.HouseholdId, person?.TenantId]))
        {
            return null;
        }

        if (await StandingRefusalAsync(
                [fire.HouseholdId, person?.TenantId, HouseholdChannels.HouseholdOf(channel).HouseholdId], person) is { } refusal)
        {
            _refusals.ByStanding(channel, fire, refusal);
            return null;
        }

        var framed = fire with { Content = FireReports.Frame(fire.Content, fire.FireReport), FireReport = null };
        switch (admission)
        {
            case FireAdmission.Delegated { Identity: var identity, Workspace: var workspace }:
                // Its writer's conversation may be deleted while this fire runs; the workspace is
                // in use for as long as this group lives.
                if (workspace is not null)
                {
                    threadResolver.WorkingIn(agentKey, workspace);
                }

                return new AdmittedTurn(channel,
                    framed with { Principal = identity.Principal, WorkspaceOf = workspace },
                    identity);
            case FireAdmission.Undelegated { Refusal: { } reason }:
                logger.LogWarning(
                    "A {Kind} fire on {ChannelId} for conversation {ConversationId} runs as nobody: its delegation was not believed ({Reason})",
                    fire.Origin!.Kind, channel.ChannelId, fire.ConversationId, reason);
                metricsPublisher.ForHousehold(HouseholdChannels.HouseholdOf(channel).HouseholdId).Publish(new ErrorEvent
                {
                    Service = "agent",
                    ErrorType = ChatMonitor.DelegationRefusedErrorType,
                    Message = $"A {fire.Origin.Kind} fire on {channel.ChannelId} for conversation {fire.ConversationId} runs as nobody: {reason}"
                });
                break;
        }

        return new AdmittedTurn(channel, framed with { Principal = null, WorkspaceOf = null }, null);
    }

    // A household's own server is believed for that household alone: a message on it naming another
    // household is a misbehaving server or a replayed token. A connection serving every household has
    // nothing to compare.
    private async Task<bool> RefusedForAnotherHouseholdAsync(
        IChannelConnection channel, ChannelMessage message, IReadOnlyList<string?> named)
    {
        if (HouseholdChannels.HouseholdOf(channel).HouseholdId is not { } own
            || named.FirstOrDefault(h => h is not null && h != own) is not { } claimed)
        {
            return false;
        }

        logger.LogWarning(
            "Refused a {What} on {ChannelId} for conversation {ConversationId}: it names household {Claimed}, but came through household {Household}'s own server",
            message.Origin is null ? "turn" : "fire", channel.ChannelId, message.ConversationId, claimed, own);
        metricsPublisher.ForHousehold(own).Publish(new ErrorEvent
        {
            Service = "agent",
            ErrorType = ChatMonitor.WrongHouseholdErrorType,
            Message = $"A message on household {own}'s {channel.ChannelId} for conversation {message.ConversationId} named household {claimed}"
        });
        await TellRefusedAsync(channel, message, RefusedTurnAnswer);
        return true;
    }

    // A conversation is one household's: the first turn's that named one, else its topic's. Another
    // household's message is refused before it joins the group or its history is read.
    private async Task<bool> RefusedForAnotherHouseholdsConversationAsync(AdmittedTurn x)
    {
        if (HouseholdChannels.HouseholdOfTurn(x.Message, x.Channel) is not { } household)
        {
            return false;
        }

        try
        {
            if (_household is null)
            {
                var topic = await threadResolver.TopicOfAsync(agentKey, _groupCt);
                (_household, _sideOf) = (topic?.TenantId ?? household, topic?.SideOf);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_groupCt.IsCancellationRequested)
        {
            // Unreadable just now: refused as an unreadable standing is, never taken for granted.
            logger.LogWarning(ex, "Could not read which household conversation {ConversationId} is", x.Message.ConversationId);
            await TellRefusedAsync(
                x.Channel, x.Message, _refusals.ByStanding(x.Channel, x.Message, new StandingRefusal.Unchecked(household)));
            return true;
        }

        if (_household == household)
        {
            return false;
        }

        logger.LogWarning(
            "Refused a message on {ChannelId}: conversation {ConversationId} is household {Holder}'s, and the message is household {Household}'s",
            x.Channel.ChannelId, x.Message.ConversationId, _household, household);
        metricsPublisher.ForHousehold(household).Publish(new ErrorEvent
        {
            Service = "agent",
            ErrorType = ChatMonitor.WrongHouseholdErrorType,
            Message = $"A message of household {household} on {x.Channel.ChannelId} named conversation {x.Message.ConversationId}, which is household {_household}'s"
        });
        await TellRefusedAsync(x.Channel, x.Message, RefusedTurnAnswer);
        return true;
    }

    // A side chat is asked about what the main chat is working on, so its files are that one's: in use for as
    // long as this group lives. The topic says which it is, as the store has it, never the channel.
    private AdmittedTurn InTheMainChatsWorkspace(AdmittedTurn turn)
    {
        if (_sideOf is not { } main || agentKey.AgentId is not { } agentId)
        {
            return turn;
        }

        var workspace = new ConversationRef(agentId, main.ConversationId);
        threadResolver.WorkingIn(agentKey, workspace);
        return turn with { Message = turn.Message with { WorkspaceOf = workspace } };
    }

    // Sugary turned off withholds its server (and the estimator's rules) from every agent, so its turns are
    // refused rather than estimated without them. A built app's ask needs the household's apps and the
    // building agent among the household's own. Asked per message, as a suspension is.
    private async Task<StandingRefusal?> FeatureRefusalAsync(string channelId, ChannelMessage message, string householdId)
    {
        if (households is null || householdId.Length == 0 || (channelId != ChannelIds.Sugary && message.AppTurn is null))
        {
            return null;
        }

        try
        {
            var household = await households.ForHouseholdAsync(householdId, _groupCt);
            return message.AppTurn is not null
                ? AppRefusal(household, message.AgentId ?? "", householdId)
                : household.Configuration?.Features.Sugary == false
                    ? new StandingRefusal.SugaryOff(householdId)
                    : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_groupCt.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read whether household {Household} lets {ChannelId} through", householdId, channelId);
            return new StandingRefusal.Unchecked(householdId);
        }
    }

    private static StandingRefusal? AppRefusal(HouseholdAgents household, string agentId, string householdId) =>
        household.Configuration?.Features.Apps != true
            ? new StandingRefusal.AppsOff(householdId)
            : household.Find(agentId) is null
                ? new StandingRefusal.AppAgentGone(householdId, agentId)
                : null;

    private Task<StandingRefusal?> StandingRefusalAsync(IReadOnlyList<string?> householdIds, IdentityClaims? person) =>
        _standing.RefusalAsync(householdIds, person, _groupCt);
}