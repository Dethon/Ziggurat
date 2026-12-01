using System.Collections.Concurrent;
using Domain.DTOs.Channel;
using McpServerApps.Store;

namespace McpServerApps.ViewerSettings;

// What each person picked in an app, kept beside its repository (BuiltAppStore.ViewerSettingsFile): one JSON
// value each, which their page saves and reads and their background script reads. Shown to nobody else, the
// author included. An author's preview has one of its own, so a draft never changes what the published app
// and its script go by.
//
// They are no part of the app's notifications: turning those off keeps them, for when they are turned on
// again. They go when the person forgets them, when they are found to have lost the app (AccessEndings), and
// with the app.
//
// Each app's file is read and rewritten one change at a time, whole.
public sealed class ViewerSettingsStore(BuiltAppStore store)
{
    private sealed record Kept(string TenantId, string UserId, bool Preview, string Json)
    {
        public bool IsOf(Account person) => TenantId == person.TenantId && UserId == person.UserId;
    }

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _apps = new(StringComparer.Ordinal);

    // JSON, or null before any were saved.
    public async Task<string?> ReadAsync(BuiltApp app, Account person, bool preview, CancellationToken ct) =>
        (await KeptList.ReadAsync<Kept>(store.ViewerSettingsFile(app), ct))
        ?.FirstOrDefault(kept => kept.IsOf(person) && kept.Preview == preview)?.Json;

    // Null forgets them. False when the app is gone.
    public Task<bool> SaveAsync(BuiltApp app, Account person, bool preview, string? json, CancellationToken ct) =>
        ChangeAsync(app, kept =>
        [
            .. kept.Where(k => !(k.IsOf(person) && k.Preview == preview)),
            .. json is null ? Array.Empty<Kept>() : [new Kept(person.TenantId, person.UserId, preview, json)]
        ], ct);

    public Task ForgetAsync(BuiltApp app, Account person, CancellationToken ct) =>
        ChangeAsync(app, kept => [.. kept.Where(k => !k.IsOf(person))], ct);

    private async Task<bool> ChangeAsync(BuiltApp app, Func<IReadOnlyList<Kept>, IReadOnlyList<Kept>> change, CancellationToken ct)
    {
        var gate = _apps.GetOrAdd(app.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (await KeptList.ReadAsync<Kept>(store.ViewerSettingsFile(app), ct) is not { } kept)
            {
                return false;
            }

            var changed = change(kept);
            return changed.SequenceEqual(kept) || await KeptList.WriteAsync(store.ViewerSettingsFile(app), changed, ct);
        }
        finally
        {
            gate.Release();
        }
    }
}