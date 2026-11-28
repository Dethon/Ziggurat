using Domain.Contracts;
using Domain.DTOs;
using Domain.Security;
using Microsoft.Extensions.Logging;

namespace Domain.Monitor;

// Which messages are built apps' asks. The apps server is the one party that knows which app a turn is for
// and what it may use, and the agent believes that of the deployment's own connection to it alone — never a
// household's server of the same name, and never a fire. Whatever else carries the descriptor is an
// ordinary turn of its channel.
internal static class AppTurns
{
    // Whether an admitted message is a check's ask: only such an ask keeps its call token past Believed, and an
    // admitted one was believed on that token alone (AppViewerCredential: neither unverified nor beside an
    // assertion). Its file writes and action runs are then made nowhere (MockedWrites).
    public static bool IsChecks(ChannelMessage admitted) => admitted is { AppTurn: not null, CheckCallToken: not null };

    public static bool IsAppsEndpoint(IHouseholdChannel channel) =>
        channel.ChannelId == AppChannels.Apps && HouseholdChannels.HouseholdOf(channel).IsEvery;

    // The message as the agent believes it. An ask is answered on its own channel alone: no review copy and
    // no other target, so an app's conversation is never minted as a topic anywhere.
    //
    // A check's call token is believed on such an ask alone: carried by anything else it is dropped, so it
    // never stands in for an ordinary turn's assertion.
    public static ChannelMessage Believed(IHouseholdChannel channel, ChannelMessage message, ILogger logger)
    {
        if (message.AppTurn is not null && IsAppsEndpoint(channel) && message.Origin is null)
        {
            return message with { ReviewCopy = null, ReplyTo = null };
        }

        if (message.CheckCallToken is not null)
        {
            logger.LogWarning(
                "Ignored a check's call token on {ChannelId} for conversation {ConversationId}: only an app turn on the deployment's apps channel carries one",
                channel.ChannelId, message.ConversationId);
        }

        if (message.AppTurn is not null)
        {
            logger.LogWarning(
                "Ignored the app turn of app {AppId} on {ChannelId} for conversation {ConversationId}: only the deployment's apps channel starts one",
                message.AppTurn.AppId, channel.ChannelId, message.ConversationId);
        }

        return message.AppTurn is null && message.CheckCallToken is null
            ? message
            : message with { AppTurn = null, CheckCallToken = null };
    }
}