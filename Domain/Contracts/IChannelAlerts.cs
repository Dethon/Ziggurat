using Domain.DTOs.Channel;
using Domain.DTOs.Voice;

namespace Domain.Contracts;

// An alert that rings on its people's channels, where no satellite can ring it or say its words, or nobody
// stops it there — a timer's, a glucose alarm's (AlertRinger). Only the agent holds the channels, so a ring is
// raised with it, which offers it wherever they are and settles it everywhere on the first dismissal; the
// raising server stops its own.
public interface IChannelAlerts
{
    // False when no agent was listening to take it: it rings on no channel.
    Task<bool> RingAsync(ChannelAlertNotification alert, CancellationToken ct);

    // Every alert of the household this server raised and still ringing on its people's channels,
    // stopped everywhere.
    Task<IReadOnlyList<DismissedAlert>> StopAllAsync(string tenantId, CancellationToken ct);
}