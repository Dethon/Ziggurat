using System.Collections.Concurrent;
using Domain.DTOs.Channel;
using McpServerApps.Background;
using McpServerApps.Store;

namespace McpServerApps.Notifications;

// Who turned each app's notifications on, kept beside the repository (BuiltAppStore.ChoicesFile): over a
// restart, gone with the app, and never in what a publish, the preview, the mount or the quota sees. Only
// whose choice it is: where they are told is WebChat's to say (WebChatDevices), so nothing an app sends can
// name a device. It lasts until they turn it off or may no longer open the app, with a device or without.
//
// Each app's file is read and rewritten one change at a time, whole. Every change goes through ChangeAsync,
// so whoever is no longer in it has what the app's script remembered of them forgotten.
public sealed class NotificationChoices(BuiltAppStore store, BackgroundStates states)
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _apps = new(StringComparer.Ordinal);

    public async Task<bool> IsOnAsync(BuiltApp app, Account person, CancellationToken ct) =>
        (await PeopleAsync(app, ct)).Contains(person);

    public async Task<IReadOnlyList<Account>> PeopleAsync(BuiltApp app, CancellationToken ct) => await ReadAsync(app, ct) ?? [];

    // False when the app is gone, as turning it off is.
    public Task<bool> TurnOnAsync(BuiltApp app, Account person, CancellationToken ct) =>
        ChangeAsync(app, people => [.. people.Append(person).Distinct()], ct);

    public Task<bool> TurnOffAsync(BuiltApp app, Account person, CancellationToken ct) =>
        ChangeAsync(app, people => [.. people.Where(p => p != person)], ct);

    private async Task<bool> ChangeAsync(
        BuiltApp app, Func<IReadOnlyList<Account>, IReadOnlyList<Account>> change, CancellationToken ct)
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
            IReadOnlyList<Account> left = [.. kept.Except(changed)];
            // Before, so a crash between the two never leaves something remembered for nobody; and after, for
            // a run that began between them.
            await states.ForgetAsync(app, left, ct);
            var written = await KeptList.WriteAsync(store.ChoicesFile(app), changed, ct);
            await states.ForgetAsync(app, left, CancellationToken.None);
            return written;
        }
        finally
        {
            gate.Release();
        }
    }

    private Task<IReadOnlyList<Account>?> ReadAsync(BuiltApp app, CancellationToken ct) =>
        KeptList.ReadAsync<Account>(store.ChoicesFile(app), ct);
}