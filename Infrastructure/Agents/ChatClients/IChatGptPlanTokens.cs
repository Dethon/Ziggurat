using Domain.DTOs.Household;

namespace Infrastructure.Agents.ChatClients;

// Where the access token of a household's ChatGPT plan is borrowed from: the accounts service, which
// alone holds what it is refreshed with. `refused` is the fingerprint of a token OpenAI refused, for
// another in its place. Null where the household is signed in to no plan, or no longer; an
// AccountsUnavailableException where it could not be asked just now.
public interface IChatGptPlanTokens
{
    Task<ChatGptPlanToken?> ChatGptPlanTokenAsync(string householdId, string? refused, CancellationToken ct);
}