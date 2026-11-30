using System.Collections.Concurrent;
using Domain.DTOs.Channel;
using McpServerApps.Background;
using McpServerApps.Store;

namespace McpServerApps.Notifications;

// A device somebody turned one app's notifications on for: what its browser's push service made, and the
// accounts session it was signed in on. It opens nothing: whoever sends asks that session again first.
public sealed record NotificationDevice(
    string TenantId, string UserId, string Endpoint, string P256dh, string Auth, string SessionId)
{
    public bool Is(Account person) => TenantId == person.TenantId && UserId == person.UserId;
}

public enum DeviceSaved
{
    Saved,
    Full,
    AppGone
}

// Who has each app's notifications on, and where, kept beside the repository (BuiltAppStore.DevicesFile):
// over a restart, gone with the app, and never in what a publish, the preview, the mount or the quota
// sees. Each app's file is read and rewritten one change at a time, whole. Every change goes through
// ChangeAsync, so a person left with no device has what the app's script remembered of them forgotten.
public sealed class NotificationDevices(BuiltAppStore store, BackgroundStates states)
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _apps = new(StringComparer.Ordinal);

    public async Task<IReadOnlyList<NotificationDevice>> OfAsync(BuiltApp app, Account person, CancellationToken ct) =>
        [.. (await ReadAsync(app, ct) ?? []).Where(device => device.Is(person))];

    // Everyone who has this app's notifications on somewhere.
    public async Task<IReadOnlyList<Account>> PeopleAsync(BuiltApp app, CancellationToken ct) =>
        PeopleOf(await ReadAsync(app, ct) ?? []);

    // An endpoint is one browser on this app's origin, and a browser is whoever last turned notifications
    // on there. A person has at most `most` of them with an app; one saved again is no other.
    public async Task<DeviceSaved> SaveAsync(BuiltApp app, NotificationDevice device, int most, CancellationToken ct)
    {
        var full = false;
        var written = await ChangeAsync(app, kept =>
        {
            var others = kept.Where(d => d.Endpoint != device.Endpoint).ToList();
            full = others.Count(d => d.Is(new Account(device.TenantId, device.UserId))) >= most;
            return full ? kept : [.. others, device];
        }, ct);
        return full ? DeviceSaved.Full : written ? DeviceSaved.Saved : DeviceSaved.AppGone;
    }

    // Exactly these, as they were judged: one turned on again meanwhile is another, and stays.
    public Task ForgetAsync(BuiltApp app, IReadOnlyCollection<NotificationDevice> judged, CancellationToken ct) =>
        judged.Count == 0 ? Task.CompletedTask : ChangeAsync(app, kept => [.. kept.Except(judged)], ct);

    public Task<bool> RemoveAsync(BuiltApp app, Account person, string endpoint, CancellationToken ct) =>
        ChangeAsync(app, kept => [.. kept.Where(d => !(d.Is(person) && d.Endpoint == endpoint))], ct);

    private async Task<bool> ChangeAsync(
        BuiltApp app, Func<IReadOnlyList<NotificationDevice>, IReadOnlyList<NotificationDevice>> change, CancellationToken ct)
    {
        var gate = _apps.GetOrAdd(app.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (await ReadAsync(app, ct) is not { } kept)
            {
                return false;
            }

            var changed = change(kept);
            IReadOnlyList<Account> left = [.. PeopleOf(kept).Except(PeopleOf(changed))];
            // Before, so a crash between the two never leaves something remembered for nobody; and after, for
            // a run that began between them.
            await states.ForgetAsync(app, left, ct);
            var written = await KeptList.WriteAsync(store.DevicesFile(app), changed, ct);
            await states.ForgetAsync(app, left, CancellationToken.None);
            return written;
        }
        finally
        {
            gate.Release();
        }
    }

    private Task<IReadOnlyList<NotificationDevice>?> ReadAsync(BuiltApp app, CancellationToken ct) =>
        KeptList.ReadAsync<NotificationDevice>(store.DevicesFile(app), ct);

    private static IReadOnlyList<Account> PeopleOf(IReadOnlyList<NotificationDevice> devices) =>
        [.. devices.Select(device => new Account(device.TenantId, device.UserId)).Distinct()];
}