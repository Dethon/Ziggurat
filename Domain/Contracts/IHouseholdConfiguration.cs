using Domain.DTOs.Household;
using Domain.Exceptions;

namespace Domain.Contracts;

// A household's configuration as each reader may see it, asked of the accounts service and kept
// briefly, dropped the moment a save of that household is announced (.claude/rules/household-config.md).
// Each reader asks for its own view alone: the service answers a view only to the callers it is for.
//
// A shared server names the household it expects — the one the call it is serving verified as — and
// hands over the proof it holds of it; the service believes only the proof, and a household it names
// that is not the expected one is refused. What is cached is keyed by the expected household, which
// the server has already verified itself.
//
// Not answered, it throws one of the two kinds of AccountsUnansweredException and nothing else: a
// HouseholdConfigRefusedException where the service refused, an AccountsUnavailableException where it could
// not be asked just now, a timeout included. So a reader never mistakes either for a household with nothing
// set, nor an outage for a refusal.
public interface IHouseholdConfiguration
{
    // The agent's view, named by id: for a turn, the household of the identity it verified; for work
    // with no call behind it (memory extraction, dreaming), the household the work carries.
    Task<AgentHouseholdConfig> ForAgentAsync(string householdId, CancellationToken ct);

    Task<HouseholdSettings> SettingsAsync(string householdId, HouseholdProof proof, CancellationToken ct);

    // None when the household has set no Idealista keys.
    Task<IdealistaKeys?> IdealistaKeysAsync(string householdId, HouseholdProof proof, CancellationToken ct);

    // The household's own web search's alone: a reader that is not one has no key to read.
    Task<BraveSearchKey?> BraveSearchKeyAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        Task.FromResult<BraveSearchKey?>(null);

    Task<SpacesSection> SpacesAsync(string householdId, HouseholdProof proof, CancellationToken ct);

    // The household's daily caps on its built apps' asks: the apps server's alone.
    Task<AppAsksSection> AppAsksAsync(string householdId, HouseholdProof proof, CancellationToken ct);

    // The household's apps' own storage limits: the apps server's alone. A reader that is not its has none.
    Task<AppStorageSection> AppStorageAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        Task.FromResult(new AppStorageSection());

    // Whether its `apps` feature is on: the apps server's alone to ask.
    Task<AppsFeature> AppsFeatureAsync(string householdId, HouseholdProof proof, CancellationToken ct);

    // The household's agents by id and name, and its default: what a person picks among on a channel.
    Task<HouseholdAgentNames> AgentNamesAsync(string householdId, HouseholdProof proof, CancellationToken ct);

    // The household's people and who reads everyone's Sugary log: Sugary's alone. A reader that is not
    // Sugary's has none to read, and nobody listed holds a grant.
    Task<HouseholdSugaryPeople> SugaryPeopleAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        Task.FromResult(new HouseholdSugaryPeople([]));

    // The household's people by name: the chat hub's, for the topic list's person filter. A reader that
    // is not the hub's names nobody.
    Task<HouseholdMemberNames> MemberNamesAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        Task.FromResult(new HouseholdMemberNames([]));

    // The households whose features turn Sugary off, the people it is off for and those nothing runs for:
    // Sugary's alone, for its glucose poller, watch engine and reminders, which wake for nobody's request
    // and so hold no proof. A reader that is not Sugary's has none.
    Task<HouseholdsWithSugaryOff> SugaryOffAsync(CancellationToken ct) =>
        Task.FromResult(new HouseholdsWithSugaryOff([], []));

    // Every household's bots: the Telegram server polls them from startup, before any call.
    Task<IReadOnlyList<HouseholdTelegramBot>> TelegramBotsAsync(CancellationToken ct);

    // Every household's own Lemonade box: the agent's alone, on its own token. A reader that is not the
    // agent's has none to read.
    Task<IReadOnlyList<HouseholdLemonadeBox>> LemonadeBoxesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<HouseholdLemonadeBox>>([]);

    // Every household and its people, for the agent's work across households with no call behind it
    // (dreaming). Asked afresh each time: nothing announces a person joining.
    Task<IReadOnlyList<HouseholdMembers>> PeopleAsync(CancellationToken ct);
}

// What a shared server holds that names a household: the agent's call token it was called with, the
// accounts service's assertion of the person it serves on its own channel, or — for a schedule or a glucose
// watch, which act for no call — the delegation the agent signed for its last write. Exactly one.
public sealed record HouseholdProof
{
    private HouseholdProof(string? callToken, string? assertion, string? delegation)
    {
        CallToken = callToken;
        Assertion = assertion;
        Delegation = delegation;
    }

    public string? CallToken { get; }
    public string? Assertion { get; }
    public string? Delegation { get; }

    public static HouseholdProof OfCallToken(string callToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(callToken);
        return new HouseholdProof(callToken, null, null);
    }

    public static HouseholdProof OfAssertion(string assertion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assertion);
        return new HouseholdProof(null, assertion, null);
    }

    public static HouseholdProof OfDelegation(string delegation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(delegation);
        return new HouseholdProof(null, null, delegation);
    }
}

// The service answered, and would not say: asked the same way again it says the same.
public sealed class HouseholdConfigRefusedException(HouseholdConfigRefused refusal)
    : AccountsUnansweredException($"The accounts service refused the household configuration ({refusal.Reason}): {refusal.Detail}")
{
    public HouseholdConfigRefused Refusal { get; } = refusal;
}