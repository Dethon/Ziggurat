using Domain.DTOs.Admin;
using Domain.DTOs.Household;

namespace WebChat.Client.State.Admin;

public record LoadHouseholdAppStorage : IAction;

public record HouseholdAppStorageLoaded(AdminAppStorage AppStorage) : IAction;

// Loaded: the limits the page was showing, so another owner's change since then is kept (AdminEdit).
public record SaveHouseholdAppStorage(AppStorageSection Limits, AppStorageSection? Loaded = null) : IAction;

public record HouseholdAppStorageSaved(AdminAppStorage AppStorage, string? Warning) : IAction;

// A load or a save the admin API did not answer with the limits: refused, not allowed, unreachable.
public record HouseholdAppStorageNotSaved(AdminNotice Notice) : IAction;

public sealed record HouseholdAppStorageState
{
    // Null until the admin API has answered with them.
    public AdminAppStorage? AppStorage { get; init; }

    public bool Saving { get; init; }

    public AdminNotice? Notice { get; init; }

    public static HouseholdAppStorageState Initial => new();
}

// Each of the household's apps' own storage limit as the admin area's apps page shows it: only ever what the
// admin API answered.
public sealed class HouseholdAppStorageStore : IDisposable
{
    private readonly Store<HouseholdAppStorageState> _store;

    public HouseholdAppStorageStore(Dispatcher dispatcher)
    {
        _store = new Store<HouseholdAppStorageState>(HouseholdAppStorageState.Initial);

        dispatcher.RegisterCatchAll(action => _store.Dispatch(action, Reduce));
    }

    public HouseholdAppStorageState State => _store.State;

    public IObservable<HouseholdAppStorageState> StateObservable => _store.StateObservable;

    public void Dispose() => _store.Dispose();

    private static HouseholdAppStorageState Reduce(HouseholdAppStorageState state, IAction action) => action switch
    {
        LoadHouseholdAppStorage => state with { AppStorage = null, Notice = null },
        HouseholdAppStorageLoaded a => state with { AppStorage = a.AppStorage },
        SaveHouseholdAppStorage => state with { Saving = true, Notice = null },
        HouseholdAppStorageSaved a => state with
        {
            AppStorage = a.AppStorage,
            Saving = false,
            Notice = a.Warning is { } warning
                ? new AdminNotice(AdminNoticeKind.Warning, warning)
                : new AdminNotice(AdminNoticeKind.Saved, "Saved.")
        },
        HouseholdAppStorageNotSaved a => state with { Saving = false, Notice = a.Notice },
        _ => state
    };
}