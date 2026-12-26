using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;

namespace Tests.Unit.McpChannelSignalR.Fixtures;

// The accounts service's spaces and agent-names views as the hub reads them: the proof must be the
// accounts service's assertion of somebody on the chat hub's channel, and the answer is the section of
// the household that assertion names — or, for a household that saved none, the one default space and
// the two templates — refused when the hub expected another household, as the real client refuses an
// answer it did not ask for.
public sealed class HouseholdSpacesAccounts : IHouseholdConfiguration
{
    // Every read fails as one of an accounts service that cannot be asked does.
    public bool Down { get; set; }

    public Dictionary<string, SpacesSection> Saved { get; } = [];

    public Dictionary<string, AgentsSection> SavedAgents { get; } = [];

    public Dictionary<string, HouseholdMemberNames> SavedPeople { get; } = [];

    public async Task<SpacesSection> SpacesAsync(string householdId, HouseholdProof proof, CancellationToken ct)
    {
        await RequireProvenAsync(householdId, proof, ct);
        return Saved.GetValueOrDefault(householdId) ?? new SpacesSection();
    }

    // The chat hub reads no app caps.
    public Task<AppAsksSection> AppAsksAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<AppsFeature> AppsFeatureAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        throw new NotSupportedException();

    public async Task<HouseholdAgentNames> AgentNamesAsync(string householdId, HouseholdProof proof, CancellationToken ct)
    {
        await RequireProvenAsync(householdId, proof, ct);
        return HouseholdAgents.Names(SavedAgents.GetValueOrDefault(householdId) ?? new AgentsSection());
    }

    public async Task<HouseholdMemberNames> MemberNamesAsync(string householdId, HouseholdProof proof, CancellationToken ct)
    {
        await RequireProvenAsync(householdId, proof, ct);
        return SavedPeople.GetValueOrDefault(householdId) ?? new HouseholdMemberNames([]);
    }

    private async Task RequireProvenAsync(string householdId, HouseholdProof proof, CancellationToken ct)
    {
        if (Down)
        {
            throw AccountsAway.Failure();
        }

        var person = await TestAssertions.Verifier().VerifyAsync(proof.Assertion, ChannelIds.SignalR, ct)
                     ?? throw Refused("the proof is no assertion of anybody on signalr");
        if (person.TenantId != householdId)
        {
            throw Refused($"the proof names household {person.TenantId}, not {householdId}");
        }
    }

    public Task<AgentHouseholdConfig> ForAgentAsync(string householdId, CancellationToken ct) =>
        throw new NotSupportedException("the hub reads the spaces, agent-names and member-names views alone");

    public Task<HouseholdSettings> SettingsAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        throw new NotSupportedException("the hub reads the spaces, agent-names and member-names views alone");

    public Task<IdealistaKeys?> IdealistaKeysAsync(string householdId, HouseholdProof proof, CancellationToken ct) =>
        throw new NotSupportedException("the hub reads the spaces, agent-names and member-names views alone");

    public Task<IReadOnlyList<HouseholdTelegramBot>> TelegramBotsAsync(CancellationToken ct) =>
        throw new NotSupportedException("the hub reads the spaces, agent-names and member-names views alone");

    public Task<IReadOnlyList<HouseholdMembers>> PeopleAsync(CancellationToken ct) =>
        throw new NotSupportedException("the hub reads the spaces, agent-names and member-names views alone");

    private static HouseholdConfigRefusedException Refused(string detail) =>
        new(new HouseholdConfigRefused(HouseholdConfigRefusal.Unproven, detail));
}