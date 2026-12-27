using Domain.DTOs.Voice;
using JetBrains.Annotations;

namespace Domain.DTOs.Channel;

// An insistent alert a server raises for its people's channels — a timer or a glucose alarm no satellite can
// ring, can say the words of, or was heard on — and the agent rings wherever they are. Only the agent holds the
// channels and their credentials, so the server puts it in its inbox like a fire; the agent offers it to each
// of its people on every channel that can show one (offer_alert) and settles it everywhere on the first
// dismissal (settle_alert), as an approval settles (AlertRelay). No turn is run and no model is asked.
[PublicAPI]
public record ChannelAlertNotification
{
    // A whole GUID, 32 hex characters: the id every satellite and channel knows it by and a dismissal names,
    // which on Telegram rides a button's 64 bytes of callback data.
    public required string AlertId { get; init; }

    // Whose alert it is: the household the verified call that set it named.
    public required string TenantId { get; init; }

    // Whom it rings for: whose chat clients are told, whose Telegram private chats it is put in, and whose
    // dismissal there counts, any one's for all of them.
    public required IReadOnlyList<Account> People { get; init; }

    // What they are told: a timer's text, or its id when it was given none; an alarm's words.
    public required string Text { get; init; }

    // Who else may stop it goes by this (AlertDismissal), so it is never left to a default.
    public required AnnounceKind Kind { get; init; }

    // The agent of the turn that set it, which on Telegram says which bot speaks to the person.
    public string? AgentId { get; init; }

    // When it stops ringing by itself, as the satellites do. A moment and not a length: it may be handed over
    // late, or twice.
    public required DateTimeOffset EndsAt { get; init; }

    // Until when the satellites have it to themselves: stopped there meanwhile, it never reaches a channel.
    public required DateTimeOffset ChannelsFrom { get; init; }

    public static string NewId() => Guid.NewGuid().ToString("N");
}

// The alert was stopped on a satellite ringing it, so wherever it still shows, it stops.
[PublicAPI]
public record ChannelAlertStoppedNotification
{
    public required string AlertId { get; init; }
}

// What a channel's server raised about an alert, as the agent reads it off the channel: one to
// ring, or one stopped at it.
[PublicAPI]
public abstract record AlertSignal
{
    public sealed record Ring(ChannelAlertNotification Alert) : AlertSignal;

    public sealed record Stop(string AlertId) : AlertSignal;
}

// An alert offered to one of its people on a channel, which shows it for as long as it rings and tells their
// phone of it again meanwhile (AlertReminders). Answered "dismissed" when they dismissed it there; "no_answer"
// when it could not be shown, or was settled or called off before they did.
[PublicAPI]
public record OfferAlertParams
{
    public required string AlertId { get; init; }
    public required Account Owner { get; init; }
    public required string Text { get; init; }
    public AnnounceKind Kind { get; init; } = AnnounceKind.Timer;
    public string? AgentId { get; init; }
    public required TimeSpan RingsFor { get; init; }
}

// The alert ended elsewhere: whatever still shows it here stops. Dismissed says whether a person
// dismissed it (on another channel, or with ./dismiss) or it rang out with nobody answering.
[PublicAPI]
public record SettleAlertParams
{
    public required string AlertId { get; init; }
    public bool Dismissed { get; init; }
}