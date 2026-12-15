using System.Collections.Concurrent;
using Domain.DTOs;
using Domain.DTOs.Household;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Agents.ChatClients;

public sealed record ChatGptPlanOptions
{
    public string ApiUrl { get; init; } = "https://api.openai.com/v1/";

    // How long a plan that reached its limit, or was refused, is left alone: OpenAI says no reset time,
    // and asking it first on every call of every turn until then would cost each a round trip.
    public TimeSpan LimitPause { get; init; } = TimeSpan.FromMinutes(5);
}

// What every client paid by a ChatGPT plan shares: the access token borrowed from the accounts service,
// kept while it lasts, and whether the plan is being left alone just now and what its household is told
// meanwhile. One for the process, so a limit one agent meets is known to the others and to memory.
public sealed class ChatGptPlanSessions(
    IChatGptPlanTokens tokens, ChatGptPlanOptions options, TimeProvider clock, ILogger<ChatGptPlanSessions>? logger = null)
{
    // Off the end of a kept token, for the request it is about to open.
    private static readonly TimeSpan _margin = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, (ChatGptPlanToken Token, DateTimeOffset Until)> _tokens = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string Answer, DateTimeOffset Until)> _paused = new(StringComparer.Ordinal);

    public Uri ResponsesUrl { get; } = new(new Uri(options.ApiUrl.TrimEnd('/') + "/"), "responses");

    public ILogger? Logger => logger;

    public DateTimeOffset Now => clock.GetUtcNow();

    // Null where the household is signed in to no plan any more. One kept of another sign-in than the
    // household's is another account's, which its owners have left.
    public async Task<ChatGptPlanToken?> TokenAsync(string householdId, string connection, CancellationToken ct) =>
        _tokens.TryGetValue(householdId, out var kept) && kept.Token.Connection == connection && kept.Until > clock.GetUtcNow()
            ? kept.Token
            : Kept(householdId, await tokens.ChatGptPlanTokenAsync(householdId, null, ct));

    // Another in place of one OpenAI refused, or null where there is none to be had.
    public async Task<ChatGptPlanToken?> InPlaceOfAsync(string householdId, ChatGptPlanToken refused, CancellationToken ct) =>
        Kept(householdId, await tokens.ChatGptPlanTokenAsync(householdId, ChatGptPlanToken.FingerprintOf(refused.AccessToken), ct));

    // What the household is told while its plan is left alone, or null while it is not.
    public string? PausedAnswer(string connection) =>
        _paused.TryGetValue(connection, out var paused) && paused.Until > clock.GetUtcNow() ? paused.Answer : null;

    public void Pause(string connection, string answer) =>
        _paused[connection] = (answer, clock.GetUtcNow() + options.LimitPause);

    private ChatGptPlanToken? Kept(string householdId, ChatGptPlanToken? token)
    {
        if (token is null)
        {
            _tokens.TryRemove(householdId, out _);
            return null;
        }

        _tokens[householdId] = (token, clock.GetUtcNow() + TimeSpan.FromSeconds(token.ValidForSeconds) - _margin);
        return token;
    }
}

// How one client's calls are paid for by its household's ChatGPT plan. OpenRouterPays: whether the calls
// the plan does not take go to OpenRouter (the household's key, or the deployment's for the home), or
// there is nothing else to send them to.
public sealed record ChatGptPlanPayment(string HouseholdId, ChatGptPlan Plan, ChatGptPlanSessions Sessions, bool OpenRouterPays)
{
    // Null where the payer has no plan, or the host borrows no tokens (a harness).
    public static ChatGptPlanPayment? Of(ModelPayer payer, ChatGptPlanSessions? sessions, bool openRouterPays) =>
        payer is { Plan: { } plan, TenantId: { Length: > 0 } household } && sessions is not null
            ? new ChatGptPlanPayment(household, plan, sessions, openRouterPays)
            : null;
}