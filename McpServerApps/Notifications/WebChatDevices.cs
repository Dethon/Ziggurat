using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace McpServerApps.Notifications;

// A device somebody has WebChat's notifications on, as WebChat keeps it, and the accounts session WebChat
// was signed in on there. It opens nothing: whoever sends asks that session again first.
public sealed record WebChatDevice(PushSubscriptionDto Kept, string SessionId);

// Where a person is told: the devices WebChat's own notifications reach (its hub's store), whichever space
// each was added from. They got there from WebChat's page, which no app's code can act as: the apps domain
// is outside the session cookie's, and that cookie is SameSite=Lax.
//
// The store is WebChat's. Nothing is added to it here, and a device leaves it only as WebChat itself would
// have it leave, its session over or its push service saying it is gone, never for anything of an app's.
public sealed class WebChatDevices(ILogger<WebChatDevices> logger, IPushSubscriptionStore? store = null)
{
    // Without WebChat's store nobody can be told anything.
    public bool Available => store is not null;

    // Null when they cannot be read now, which is not none. A device kept since before WebChat kept
    // sessions has none to be judged on, and is told nothing until WebChat is opened there again.
    public async Task<IReadOnlyList<WebChatDevice>?> OfAsync(Account person, CancellationToken ct)
    {
        if (store is null)
        {
            return [];
        }

        try
        {
            return
            [
                .. from kept in await store.GetByPersonAsync(person.UserId, ct)
                where kept.SessionId is not null
                select new WebChatDevice(kept, kept.SessionId!)
            ];
        }
        catch (Exception ex) when (Unreachable(ex))
        {
            logger.LogWarning("WebChat's devices could not be read: {Failure}", ex.GetType().Name);
            return null;
        }
    }

    // Exactly as they were judged: one added again meanwhile is another, and stays. One that cannot be removed
    // now is judged again at the next send.
    public async Task ForgetAsync(Account person, IReadOnlyCollection<WebChatDevice> gone, CancellationToken ct)
    {
        try
        {
            await Task.WhenAll(gone.Select(device => store?.RemoveUnchangedAsync(person.UserId, device.Kept, ct) ?? Task.CompletedTask));
        }
        catch (Exception ex) when (Unreachable(ex))
        {
            logger.LogWarning("{Count} of WebChat's devices could not be removed: {Failure}", gone.Count, ex.GetType().Name);
        }
    }

    private static bool Unreachable(Exception ex) => ex is RedisException or TimeoutException;
}