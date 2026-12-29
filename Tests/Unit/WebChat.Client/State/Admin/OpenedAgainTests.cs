using Domain.DTOs.Admin;
using Domain.DTOs.Household;
using Shouldly;
using WebChat.Client.State;
using WebChat.Client.State.Admin;

namespace Tests.Unit.WebChat.Client.State.Admin;

// The stores outlive the page, so one opened again drew what it had been answered before, ready to be edited, and the
// answer to this opening put every field back as it landed: what an owner had typed by then was gone.
public sealed class OpenedAgainTests
{
    public static TheoryData<string> Pages => [.. _pages.Keys];

    private static readonly Dictionary<string, (Func<Dispatcher, (IDisposable Store, Func<object?> Answer)> Store, IAction Load, IAction Loaded)> _pages = new()
    {
        ["settings"] = (of => On(new HouseholdSettingsStore(of), store => store.State.Settings),
            new LoadHouseholdSettings(), new HouseholdSettingsLoaded(new HouseholdSettings())),
        ["features"] = (of => On(new HouseholdFeaturesStore(of), store => store.State.Features),
            new LoadHouseholdFeatures(), new HouseholdFeaturesLoaded(new FeaturesSection())),
        ["spaces"] = (of => On(new HouseholdSpacesStore(of), store => store.State.Spaces),
            new LoadHouseholdSpaces(), new HouseholdSpacesLoaded(new AdminSpaces([], []))),
        ["agents"] = (of => On(new HouseholdAgentsStore(of), store => store.State.Agents),
            new LoadHouseholdAgents(), new HouseholdAgentsLoaded(new AdminAgents(null, [], [], 4000))),
        ["members"] = (of => On(new HouseholdMembersStore(of), store => store.State.Members),
            new LoadHouseholdMembers(), new HouseholdMembersLoaded(new AdminMembers([]))),
        ["servers"] = (of => On(new HouseholdServersStore(of), store => store.State.Servers),
            new LoadHouseholdServers(), new HouseholdServersLoaded(new AdminServers([]))),
        ["keys"] = (of => On(new HouseholdKeysStore(of), store => store.State.Keys),
            new LoadHouseholdKeys(), new HouseholdKeysLoaded(new HouseholdKeys(false, null, null, []))),
        ["app asks"] = (of => On(new HouseholdAppAsksStore(of), store => store.State.AppAsks),
            new LoadHouseholdAppAsks(), new HouseholdAppAsksLoaded(new AdminAppAsks(new AppAsksSection()))),
        ["app storage"] = (of => On(new HouseholdAppStorageStore(of), store => store.State.AppStorage),
            new LoadHouseholdAppStorage(), new HouseholdAppStorageLoaded(new AdminAppStorage(new AppStorageSection())))
    };

    [Theory]
    [MemberData(nameof(Pages))]
    public void APageOpenedAgain_ShowsNothingToEdit_UntilItIsAnswered(string page)
    {
        var (made, load, loaded) = _pages[page];
        var dispatcher = new Dispatcher();
        var (store, answer) = made(dispatcher);
        using var _ = store;
        dispatcher.Dispatch(load);
        dispatcher.Dispatch(loaded);
        answer().ShouldNotBeNull();

        dispatcher.Dispatch(load);

        answer().ShouldBeNull();
    }

    private static (IDisposable, Func<object?>) On<T>(T store, Func<T, object?> answer) where T : IDisposable => (store, () => answer(store));
}