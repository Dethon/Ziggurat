using System.Collections.Concurrent;
using Domain.DTOs.Channel;
using McpServerApps.Store;

namespace McpServerApps.Background;

// What an app's background script remembers for each person between runs: one JSON value, kept beside the
// repository (BuiltAppStore.StateFile) for as long as that person has the app's notifications on.
//
// Turning them off, or losing the app, forgets it (NotificationChoices), and ends what any run under way holds: that run
// keeps nothing, even where they turned notifications on again before it ended.
public sealed class BackgroundStates(BuiltAppStore store)
{
    private sealed record Kept(string TenantId, string UserId, string Json)
    {
        public bool Is(Account person) => TenantId == person.TenantId && UserId == person.UserId;
    }

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _apps = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<RunState, bool> _open = new();

    // Held from before a run's person is judged, so whatever ends for them after that ends this too.
    public RunState Open(BuiltApp app, Account person)
    {
        var state = new RunState(this, app, person);
        _open[state] = true;
        return state;
    }

    public Task ForgetAsync(BuiltApp app, IReadOnlyCollection<Account> people, CancellationToken ct) =>
        people.Count == 0
            ? Task.CompletedTask
            : OneAtATimeAsync(app, ct, async () =>
            {
                foreach (var run in _open.Keys.Where(run => run.App.Id == app.Id && people.Contains(run.Person)))
                {
                    run._over = true;
                }

                if (await KeptList.ReadAsync<Kept>(store.StateFile(app), ct) is { } kept && kept.Any(k => people.Any(k.Is)))
                {
                    await KeptList.WriteAsync(store.StateFile(app), kept.Where(k => !people.Any(k.Is)), ct);
                }
            });

    internal async Task<string?> ReadAsync(BuiltApp app, Account person, CancellationToken ct) =>
        (await KeptList.ReadAsync<Kept>(store.StateFile(app), ct))?.FirstOrDefault(kept => kept.Is(person))?.Json;

    internal Task KeepAsync(RunState run, string json, CancellationToken ct) =>
        OneAtATimeAsync(run.App, ct, async () =>
        {
            if (!run._over && await KeptList.ReadAsync<Kept>(store.StateFile(run.App), ct) is { } kept)
            {
                await KeptList.WriteAsync(store.StateFile(run.App),
                    [.. kept.Where(k => !k.Is(run.Person)), new Kept(run.Person.TenantId, run.Person.UserId, json)], ct);
            }
        });

    internal void Close(RunState run) => _open.TryRemove(run, out _);

    private async Task OneAtATimeAsync(BuiltApp app, CancellationToken ct, Func<Task> work)
    {
        var gate = _apps.GetOrAdd(app.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await work();
        }
        finally
        {
            gate.Release();
        }
    }
}

// One run's hold on what its app remembers for its person: kept only where the run ended as it should
// (KeepAsync), and only while its notifications are on for them.
public sealed class RunState(BackgroundStates states, BuiltApp app, Account person) : IDisposable
{
    internal BuiltApp App => app;

    internal Account Person => person;

    // They were turned off for the person since: there is nobody to remember it for.
    internal volatile bool _over;

    public ScriptState Value { get; } = new(ct => states.ReadAsync(app, person, ct));

    public Task KeepAsync(CancellationToken ct) => Value.Set is { } json ? states.KeepAsync(this, json, ct) : Task.CompletedTask;

    public void Dispose() => states.Close(this);
}