using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Extensions;
using Domain.Security.Signing;
using Microsoft.Extensions.AI;

namespace Domain.Monitor;

// What a person said, as the conversation keeps it: everything but what only a run asks for. The one way it is
// built, whoever keeps it, since a page knows a message it reads back for the one it drew by what this puts on it.
public static class PersonsMessage
{
    public static ChatMessage Of(
        ChannelMessage message, IReadOnlyList<DeliveryTarget> targets, IdentityClaims? identity, string? channelHouseholdId,
        DateTimeOffset at)
    {
        var userMessage = new ChatMessage(ChatRole.User, message.Content);
        userMessage.SetSenderId(message.Sender);
        userMessage.SetLocation(message.Location);
        userMessage.SetSatelliteId(message.SatelliteId);
        userMessage.SetDismissedAlert(message.DismissedAlert);
        userMessage.SetSentAs(message.SentAs);
        userMessage.SetConfigPatch(message.ConfigPatch);
        userMessage.SetSideChat(message.SideChat);

        // A reroll's message goes as itself, by its entry id.
        if (message.RerunOf is { } rerun)
        {
            userMessage.SetEntryId(rerun);
        }

        userMessage.SetRetryOf(message.RetryOf);

        // Continue's ask is hidden: never drawn, counted or remembered.
        if (message.Continuation)
        {
            userMessage.MarkContinuation();
        }

        if (message.Spoken)
        {
            userMessage.MarkSpoken();
        }

        userMessage.SetResponseFormat(message.ResponseFormat);
        userMessage.SetAppTurn(message.AppTurn);
        // References only; the bytes are put back on the way to the model (ADR 0020). The channel and
        // household name who still holds them.
        userMessage.SetAttachments(message.Attachments);
        userMessage.SetAttachmentChannelId(
            message.Attachments is { Count: > 0 } ? message.ChannelId : null);
        userMessage.SetAttachmentHouseholdId(
            message.Attachments is { Count: > 0 } ? channelHouseholdId : null);
        userMessage.SetTimestamp(at);
        // Every call the turn makes, a worker's included, is signed as this identity.
        userMessage.SetConversationContext(
            DeliveryTargetResolver.BuildConversationContext(message, targets) with { Identity = identity });
        return userMessage;
    }

    // One no run took, on the line as the turn that ended so is. A summary ask is kept as one: as words, the page
    // would offer to continue it.
    public static ChatMessage OfNoRun(
        ChannelMessage message, IdentityClaims? identity, string? channelHouseholdId, DateTimeOffset at)
    {
        var userMessage = Of(message, [], identity, channelHouseholdId, at);
        if (AsksForASummary(message))
        {
            userMessage.MarkCompaction();
        }

        return userMessage;
    }

    public static bool AsksForASummary(ChannelMessage message) =>
        ChatCommandParser.Parse(message.Content) is ChatCommand.Compact;
}