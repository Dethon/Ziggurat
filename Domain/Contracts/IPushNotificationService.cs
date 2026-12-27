using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;

namespace Domain.Contracts;

// A space is a household's, so a push to one names the household whose space it goes to.
public interface IPushNotificationService
{
    Task SendToSpaceAsync(string tenantId, string spaceSlug, PushNotice notice, CancellationToken ct = default);

    // One person's subscriptions in the space, for news only they may know: a private topic's.
    Task SendToPersonAsync(Account person, string spaceSlug, PushNotice notice, CancellationToken ct = default);

    // Every phone they have, whichever space each was added from, for what is about them and no space: their
    // alarms.
    Task SendToEveryPhoneAsync(Account person, PushNotice notice, CancellationToken ct = default);
}