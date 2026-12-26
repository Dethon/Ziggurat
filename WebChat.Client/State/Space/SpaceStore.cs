using Domain.DTOs.WebChat;
using WebChat.Client.State.Visits;

namespace WebChat.Client.State.Space;

public record SelectSpace(string Slug) : IAction;

// Rejoined is the space this page already shows, named again: the hub is told a page's space on every
// connection, and by a first load of a page already drawn from its last visit. No other space was opened,
// so the person stays on the list and the agent they were on.
public record SpaceValidated(
    string Slug, string Name, string AccentColor, string? DefaultAgent = null, bool Rejoined = false) : IAction;

public record InvalidSpace : IAction;

// Ask the hub again what the space switcher offers (it is opened, or a space was joined).
public record LoadSwitcher : IAction;

public record SwitcherLoaded(IReadOnlyList<SwitcherEntry> Entries) : IAction;

public sealed class SpaceStore : IDisposable
{
    private readonly Store<SpaceState> _store;

    // The catch-all registered here runs synchronously before SpaceEffect's async handler,
    // so effects can read up-to-date state (e.g. CurrentSlug) immediately after dispatch.
    public SpaceStore(Dispatcher dispatcher)
    {
        _store = new Store<SpaceState>(SpaceState.Initial);

        dispatcher.RegisterCatchAll(action => _store.Dispatch(action, Reduce));
    }

    public SpaceState State => _store.State;
    public IObservable<SpaceState> StateObservable => _store.StateObservable;
    public void Dispose() => _store.Dispose();

    private static SpaceState Reduce(SpaceState state, IAction action) => action switch
    {
        SelectSpace a => state with { CurrentSlug = a.Slug, Named = state.Named && state.CurrentSlug == a.Slug },
        SpaceValidated a => new SpaceState
        {
            CurrentSlug = a.Slug, SpaceName = a.Name, AccentColor = a.AccentColor, DefaultAgent = a.DefaultAgent,
            Named = true, Switcher = state.Switcher
        },
        // Named, as the hub named it then: the manifest it links is the one an install already read.
        LastVisitRestored a when !state.Named && a.Visit.Slug == state.CurrentSlug => new SpaceState
        {
            CurrentSlug = a.Visit.Slug, SpaceName = a.Visit.SpaceName, AccentColor = a.Visit.AccentColor,
            DefaultAgent = a.Visit.DefaultAgent, Named = true, Switcher = a.Visit.Switcher
        },
        InvalidSpace => SpaceState.Initial with { Switcher = state.Switcher },
        SwitcherLoaded a => state with { Switcher = a.Entries },
        _ => state
    };
}