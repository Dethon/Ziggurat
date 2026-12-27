using Domain.DTOs.Channel;
using Domain.DTOs.Voice;

namespace Domain.Contracts;

// Stops what rings on people's chat clients and Telegram and is the asker's to stop (AlertDismissal.MayStop),
// whichever server raised it. Only the agent knows all of it (AlertRelay). What rings there and is not theirs is
// neither stopped nor told of. The satellites, which anyone at home may silence, are IAlertDismisser's.
public interface IChannelAlertDismisser
{
    // Null when the agent could not be asked, which is not that nothing rings.
    Task<IReadOnlyList<DismissedAlert>?> DismissAsync(AlertDismissal asked, CancellationToken ct);
}