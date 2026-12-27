using Domain.DTOs.Channel;
using Domain.DTOs.Voice;

namespace Domain.Contracts;

// Stops what rings for one person on their chat clients and Telegram, whichever server raised it. Only the agent
// knows all of it (AlertRelay), and it is theirs to stop: somebody else at home is answered as if nothing rang.
// The satellites, which anyone there may silence, are IAlertDismisser's.
public interface IChannelAlertDismisser
{
    // Null when the agent could not be asked, which is not that nothing rings.
    Task<IReadOnlyList<DismissedAlert>?> DismissAsync(Account person, CancellationToken ct);
}