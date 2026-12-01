using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;

namespace Domain.Contracts;

// A person's phones, kept under their user id, and each household's spaces' phones under the
// household's id: two households may both have a "default" space, and a push to one never reaches the
// other's phones.
public interface IPushSubscriptionStore
{
    Task SaveAsync(Account person, PushSubscriptionDto subscription, string spaceSlug = "default", string? replacingEndpoint = null, CancellationToken ct = default);

    // Whatever it is by now, if it is still theirs: what its person asked for.
    Task RemoveAsync(string userId, string endpoint, CancellationToken ct = default);

    // Only as it was read: one subscribed again since, by them or by anybody else, is another. What anything
    // but its person found out about it, which took its time.
    Task RemoveUnchangedAsync(string userId, PushSubscriptionDto read, CancellationToken ct = default);

    Task<IReadOnlyList<(string UserId, PushSubscriptionDto Subscription)>> GetAllAsync(CancellationToken ct = default);

    // This person's phones, whichever space each was subscribed in, and nobody else's.
    Task<IReadOnlyList<PushSubscriptionDto>> GetByPersonAsync(string userId, CancellationToken ct = default);

    Task<IReadOnlyList<(string UserId, PushSubscriptionDto Subscription)>> GetBySpaceAsync(string tenantId, string spaceSlug, CancellationToken ct = default);
}