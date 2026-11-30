using System.Collections.Concurrent;
using System.Text.Json;
using Domain.DTOs.Channel;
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
// sees. Each app's file is read and rewritten one change at a time, whole.
public sealed class NotificationDevices(BuiltAppStore store)
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _apps = new(StringComparer.Ordinal);

    public async Task<IReadOnlyList<NotificationDevice>> OfAsync(BuiltApp app, Account person, CancellationToken ct) =>
        [.. (await ReadAsync(app, ct) ?? []).Where(device => device.Is(person))];

    // Everyone who has this app's notifications on somewhere.
    public async Task<IReadOnlyList<Account>> PeopleAsync(BuiltApp app, CancellationToken ct) =>
        [.. (await ReadAsync(app, ct) ?? []).Select(device => new Account(device.TenantId, device.UserId)).Distinct()];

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
            return await ReadAsync(app, ct) is { } kept && await WriteAsync(app, change(kept), ct);
        }
        finally
        {
            gate.Release();
        }
    }

    // None yet is none; null is the app gone.
    private async Task<IReadOnlyList<NotificationDevice>?> ReadAsync(BuiltApp app, CancellationToken ct)
    {
        try
        {
            await using var stream = File.OpenRead(store.DevicesFile(app));
            return await JsonSerializer.DeserializeAsync<List<NotificationDevice>>(stream, _json, ct) ?? [];
        }
        catch (FileNotFoundException)
        {
            return [];
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    // False when the app was deleted meanwhile: its directory is never made again.
    private async Task<bool> WriteAsync(BuiltApp app, IReadOnlyList<NotificationDevice> devices, CancellationToken ct)
    {
        var file = store.DevicesFile(app);
        var temp = file + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(devices, _json), ct);
            File.Move(temp, file, overwrite: true);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }
}