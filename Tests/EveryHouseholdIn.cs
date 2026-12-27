using Domain.Contracts;
using Domain.DTOs.Household;

namespace Tests;

// The household configuration a shared server reads, for a test or an eval stack with no accounts
// service: every household is set in one zone (but those `zones` names) and has set no Idealista keys, whatever proof is shown.
// What a server makes of a real household's section, asked with what its call proved, is
// CallHouseholdTests' (seam 4); a stack that only needs the zone its dates are read in takes this.
// `agents` are every household's agents, for a stack whose schedules mount lists them; `sugaryPeople`
// every household's people as Sugary's view answers them (nobody, and so nobody granted, by default);
// `sugaryOff` which households turn Sugary off and whom it is off for (none by default), asked each time so a test can switch
// one, or throw for an accounts service that cannot answer. `braveKeys` are the households' search keys
// by id; with none every household holds a placeholder, for a stack whose Brave is a fake. `spaces` each
// household's spaces section, asked each time so a test can share or unshare an app (the one default
// space by default), or throw for an accounts service that cannot answer. `appAsks` each household's daily
// caps on its apps' asks, and `appStorage` its apps' own storage limits, asked each time likewise (none set by
// default). `appsFeature` whether each
// household's apps feature is on, asked each time likewise (on by default). `paying` what every household
// pays for its models with, asked each time likewise (unsaid by default, which offers every model). `settings`
// each household's settings section in place of one naming its zone, asked each time likewise.
internal sealed class EveryHouseholdIn(
    TimeZoneInfo zone, IReadOnlyList<HouseholdAgentName>? agents = null,
    IReadOnlyDictionary<string, TimeZoneInfo>? zones = null, HouseholdSugaryPeople? sugaryPeople = null,
    Func<HouseholdsWithSugaryOff>? sugaryOff = null,
    IReadOnlyDictionary<string, BraveSearchKey>? braveKeys = null,
    Func<string, SpacesSection>? spaces = null,
    Func<string, AppAsksSection>? appAsks = null,
    Func<string, AppStorageSection>? appStorage = null,
    Func<string, AppsFeature>? appsFeature = null,
    Func<bool>? agentNamesDown = null,
    Func<HouseholdPaying?>? paying = null,
    Func<string, HouseholdSettings>? settings = null) : IHouseholdConfiguration
{
    public Task<BraveSearchKey?> BraveSearchKeyAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        Task.FromResult(braveKeys is null ? new BraveSearchKey("stand-in") : braveKeys.GetValueOrDefault(householdId));

    public Task<HouseholdsWithSugaryOff> SugaryOffAsync(CancellationToken ct) =>
        Task.FromResult(sugaryOff?.Invoke() ?? new HouseholdsWithSugaryOff([], []));

    public Task<AgentHouseholdConfig> ForAgentAsync(string householdId, CancellationToken ct) =>
        throw new NotSupportedException("a shared server's stand-in answers no agent");

    public Task<HouseholdSettings> SettingsAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        Task.FromResult(settings?.Invoke(householdId)
                        ?? new HouseholdSettings { Name = "Casa", TimeZone = (zones?.GetValueOrDefault(householdId) ?? zone).Id });

    public Task<IdealistaKeys?> IdealistaKeysAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        Task.FromResult<IdealistaKeys?>(null);

    public Task<SpacesSection> SpacesAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        Task.FromResult(spaces?.Invoke(householdId) ?? new SpacesSection());

    public Task<AppAsksSection> AppAsksAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        Task.FromResult(appAsks?.Invoke(householdId) ?? new AppAsksSection());

    public Task<AppStorageSection> AppStorageAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        Task.FromResult(appStorage?.Invoke(householdId) ?? new AppStorageSection());

    public Task<AppsFeature> AppsFeatureAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        Task.FromResult(appsFeature?.Invoke(householdId) ?? new AppsFeature(true));

    public Task<IReadOnlyList<HouseholdTelegramBot>> TelegramBotsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<HouseholdTelegramBot>>([]);

    public Task<HouseholdAgentNames> AgentNamesAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        agents is null
            ? throw new NotSupportedException("a shared server's stand-in lists no agents")
            : agentNamesDown?.Invoke() == true ? throw AccountsAway.Failure()
            : Task.FromResult(new HouseholdAgentNames(agents.FirstOrDefault()?.Id, agents) { Paying = paying?.Invoke() });

    public Task<HouseholdSugaryPeople> SugaryPeopleAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        Task.FromResult(sugaryPeople ?? new HouseholdSugaryPeople([]));

    public Task<IReadOnlyList<HouseholdMembers>> PeopleAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<HouseholdMembers>>([]);
}