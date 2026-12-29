using Domain.DTOs.Channel;
using JetBrains.Annotations;

namespace Domain.DTOs;

[PublicAPI]
public record ChannelMessage
{
    public required string ConversationId { get; init; }
    public required string Content { get; init; }
    public required string Sender { get; init; }
    public required string ChannelId { get; init; }
    public string? AgentId { get; init; }
    public string? UserId { get; init; }
    public Principal? Principal { get; init; }

    // The accounts service's assertion the channel carried, unverified: the conversation group checks
    // it as the message arrives and nothing else reads it (ChannelMessageNotification.Assertion).
    public string? Assertion { get; init; }

    // A check's ask's call token as the apps channel carried it, unverified: the conversation group checks it
    // on an app turn alone (ChannelMessageNotification.CheckCallToken).
    public string? CheckCallToken { get; init; }

    // A fire's delegation as its server carried it, unverified: the conversation group checks it as
    // the fire arrives and nothing else reads it (ChannelMessageNotification.Delegation).
    public FireDelegation? Delegation { get; init; }

    // The conversation whose sandbox workspace the turn works in where it is not its own: a fire's verified
    // delegation's, or a side chat's main chat, set by the conversation group as it admits the turn. No channel
    // carries it, so no server can name one.
    public ConversationRef? WorkspaceOf { get; init; }

    // What the fire's server reported beside what it asks (ChannelMessageNotification.FireReport): the
    // conversation group frames it as a report around Content once the delegation was checked.
    public string? FireReport { get; init; }

    // The household a fire's server says its object is kept under (ChannelMessageNotification.HouseholdId):
    // the conversation group refuses the fire while that household is suspended, and believes it for
    // nothing else.
    public string? HouseholdId { get; init; }

    public IReadOnlyList<ReplyTarget>? ReplyTo { get; init; }
    public MessageOrigin? Origin { get; init; }
    public string? Location { get; init; }
    public string? SatelliteId { get; init; }
    public string? DismissedAlert { get; init; }
    public AgentConfigPatch? ConfigPatch { get; init; }

    // The entry id of the message the conversation ends on, when this turn answers it again (a reroll).
    public string? RerunOf { get; init; }

    // The failed message this one says again (ChannelMessageNotification.RetryOf).
    public string? RetryOf { get; init; }

    // Continue's hidden ask (Domain.Conversations.Continuation).
    public bool Continuation { get; init; }

    // Said aloud in WebChat's voice mode (ChannelMessageNotification.Spoken).
    public bool Spoken { get; init; }

    // Steer now: a turn like any other, which also cuts its own person's running turn at its next tool
    // boundary (ChannelMessageNotification.Steer).
    public bool Steer { get; init; }
    public ResponseFormat? ResponseFormat { get; init; }

    // A built app's ask (ChannelMessageNotification.AppTurn), unverified: the conversation group keeps
    // it only on a message from the deployment's `apps` channel endpoint and drops it everywhere else.
    public AppTurn? AppTurn { get; init; }

    // The channel asks for this conversation to be shown on the review host too (ADR 0046).
    public ReviewCopy? ReviewCopy { get; init; }

    // The turn this message opens, when the channel had one to mint. A channel that must know the
    // value before the reply comes back — voice, which dispatches a transcript and then has to
    // recognise the answer to it — mints it here; everyone else leaves it null and the conversation
    // group mints one as it admits the message.
    public string? TurnKey { get; init; }

    // The id the sending page gave it (ChannelMessageNotification.SentAs).
    public string? SentAs { get; init; }

    // On a cancel: the turn keys of the messages the stop handed back to their senders, of which the
    // agent keeps no turn (ChannelCancelNotification.ReturnedTurnKeys).
    public IReadOnlyList<string>? ReturnedTurnKeys { get; init; }

    // Sent in a side chat, and whether its sender still reads the main chat (ChannelMessageNotification.SideChat).
    public SideChatNote? SideChat { get; init; }

    // Files sent with this message, as references rather than bytes. Where the bytes rest is the
    // channel's own business — an upload store, or the transport that already keeps them — and
    // they are fetched back only on the way to the model (ADR 0020).
    public IReadOnlyList<AttachmentReference>? Attachments { get; init; }

    // What the agent takes a message a channel sent it for.
    public static ChannelMessage Of(string channelId, ChannelMessageNotification notification) => new()
    {
        ConversationId = notification.ConversationId,
        Content = notification.Content,
        Sender = notification.Sender,
        ChannelId = channelId,
        AgentId = notification.AgentId,
        UserId = notification.UserId,
        Principal = notification.Principal,
        Assertion = notification.Assertion,
        CheckCallToken = notification.CheckCallToken,
        Delegation = notification.Delegation,
        FireReport = notification.FireReport,
        HouseholdId = notification.HouseholdId,
        ReplyTo = notification.ReplyTo,
        Origin = notification.Origin,
        Location = notification.Location,
        SatelliteId = notification.SatelliteId,
        DismissedAlert = notification.DismissedAlert,
        ConfigPatch = notification.ConfigPatch,
        RerunOf = notification.RerunOf,
        RetryOf = notification.RetryOf,
        Continuation = notification.Continuation,
        Spoken = notification.Spoken,
        Steer = notification.Steer,
        ResponseFormat = notification.ResponseFormat,
        AppTurn = notification.AppTurn,
        ReviewCopy = notification.ReviewCopy,
        TurnKey = notification.TurnKey,
        SentAs = notification.SentAs,
        SideChat = notification.SideChat,
        Attachments = notification.Attachments
    };
}