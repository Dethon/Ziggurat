namespace Infrastructure.Clients.Push;

public interface IPushMessageSender
{
    // heldFor: how long its push service may keep it for a device it cannot reach; null for as long as it will.
    Task SendAsync(string endpoint, string p256dh, string auth, string payload, TimeSpan? heldFor = null,
        CancellationToken ct = default);
}