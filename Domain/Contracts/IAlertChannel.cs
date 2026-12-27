using Domain.DTOs.Channel;
using JetBrains.Annotations;

namespace Domain.Contracts;

// A channel connection as an insistent alert sees it (AlertRelay): what its server raises, and
// whether it can put one to a person. A contract beside IChannelConnection rather than inside it,
// since an alert is no part of a turn — nothing a conversation group, a delivery or an approval
// asks of a channel changes for it.
//
// Not connected is three behaviours, like the five of IChannelConnection: Alerts yields nothing
// until the server is connected again, an offer is not to be taken now, and a settle was not told. Neither
// waits: whether to try again is the relay's, which knows until when.
[PublicAPI]
public interface IAlertChannel : IHouseholdChannel
{
    // Everything this channel's server raised, for as long as the connection object lives: alerts to
    // ring, and alerts stopped at it, raised there or not (a satellite's dismissal).
    IAsyncEnumerable<AlertSignal> Alerts { get; }

    // Completes when the server is next connected to, anew or again. What was read before asking it for something
    // that came to nothing says when to ask again.
    Task NextConnection { get; }

    // The alert put to one of its people here, held until they dismiss it here, it ends elsewhere or it is called
    // off.
    Task<AlertAnswer> OfferAlertAsync(OfferAlertParams offer, CancellationToken ct);

    // The alert ended: whatever still shows it here, to any of its people, stops, saying whether it was
    // dismissed or rang out. A no-op for an alert this channel never showed. False when it could not be told now.
    Task<bool> SettleAlertAsync(string alertId, bool dismissed, CancellationToken ct);
}

public enum AlertAnswer
{
    // Not connected, or it failed: another try may be shown.
    NotNow,

    // Nobody dismissed it here, and it is not to be offered here again: a channel that shows no alert, a person it
    // cannot reach, or an alert that ended.
    NotDismissed,
    Dismissed
}