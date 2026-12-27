using Accounts.Internal;
using Accounts.Settings;
using Domain.DTOs.Household;
using Domain.DTOs.Tunnel;
using Domain.Security;
using Domain.Security.Signing;

namespace Accounts.Configuration;

public abstract record HouseholdProven
{
    public sealed record Household(string Id) : HouseholdProven;

    public sealed record Refused(int Status, HouseholdConfigRefused Refusal) : HouseholdProven;
}

// Which household a question about configuration is for, from something signed and never from a
// parameter a caller picks: a shared server's credential alone must not open another household's
// section. A shared server forwards what it was handed — the agent's call token for it, which must be
// signed for that server, or this service's assertion of the person it serves, which must name that
// server's channel — and the household is the one the signed claims carry. The agent names the
// household itself (it signs every call token, so there is nothing it could prove that it did not
// say), and proves only that it is the agent, with a token of its own for the configuration: its
// credential here is one SexyTime's server holds too.
public sealed class HouseholdProofs
{
    private readonly TokenVerifier _agent;
    private readonly TokenVerifier _accounts;

    public HouseholdProofs(AccountsSettings settings, SigningKeyStore ownKeys, AccountsClock clock, IHttpClientFactory http)
    {
        var policy = settings.Mcp.TokenVerification;
        // The agent signs on the wall clock, so its tokens are checked on it, never on the service's
        // own clock, which a test moves; this service's assertions are dated by its own.
        _agent = new TokenVerifier(
            TokenIssuers.Agent,
            new JwksCache(ct => http.CreateClient(nameof(HouseholdProofs)).GetStringAsync(settings.AgentKeysUrl, ct),
                TimeProvider.System, policy),
            TimeProvider.System,
            policy);
        _accounts = new TokenVerifier(TokenIssuers.Accounts, ownKeys, clock.Time, policy);
    }

    public async Task<HouseholdProven> AgentAsync(HouseholdConfigQuery query, CancellationToken ct)
    {
        if (query is not { HouseholdId.Length: > 0, Assertion: null })
        {
            return BadQuery("the agent names the household and presents its own token for the configuration, and nothing else");
        }

        return await AgentsOwnAsync(query, ct) ?? (HouseholdProven)new HouseholdProven.Household(query.HouseholdId);
    }

    // The agent asking about every household at once (dreaming's walk) names none, and proves only that
    // it is the agent, as for its own view. Null when it did.
    public async Task<HouseholdProven.Refused?> AgentItselfAsync(HouseholdConfigQuery query, CancellationToken ct) =>
        query is { HouseholdId: null, Assertion: null, Delegation: null }
            ? await AgentsOwnAsync(query, ct)
            : BadQuery("asked about every household, the agent names none and presents its own token alone");

    // `callers` are the names the presented credential matched that may read the view asked for.
    public async Task<HouseholdProven> SharedAsync(HouseholdConfigQuery query, IReadOnlyList<string> callers, CancellationToken ct)
    {
        if (query.HouseholdId is not null)
        {
            return BadQuery("a shared server never names a household: the call token or assertion it holds does");
        }

        if (new[] { query.CallToken, query.Assertion, query.Delegation }.Count(proof => proof is not null) != 1
            || query is { CallToken.Length: 0 } or { Assertion.Length: 0 } or { Delegation.Length: 0 })
        {
            return BadQuery("a shared server presents a call token, an assertion or a delegation, exactly one");
        }

        IReadOnlyList<string> kept = [.. callers.Select(InternalCallers.DelegatedKindOf).OfType<string>()];
        if (query.Delegation is not null && kept.Count == 0)
        {
            return BadQuery("only a server that keeps what a delegation is for proves a household with one");
        }

        return query switch
        {
            { CallToken: { } token } => await CallTokenAsync(token, callers, ct),
            { Assertion: { } assertion } => await AssertionAsync(assertion, callers, ct),
            _ => await DelegationAsync(query.Delegation!, kept, ct)
        };
    }

    // A household's own web search, whose tunnel credential already named its household: the call token
    // it was handed must be signed for that very server and act for that household, so a credential
    // alone reads no key, and one household's credential opens no other's with a token of theirs.
    public async Task<HouseholdProven> OwnWebSearchAsync(HouseholdConfigQuery query, string household, CancellationToken ct)
    {
        if (query is not { HouseholdId: null, Assertion: null, Delegation: null, CallToken.Length: > 0 })
        {
            return BadQuery("a household's web search presents the call token it was handed, and nothing else");
        }

        var verified = await _agent.VerifyAsync(
            query.CallToken, TokenAudiences.CallTo(ServerAddress.Tunnelled(household, HouseholdServerNames.WebSearch)), ct);
        return verified switch
        {
            { IsVerified: false } => NotVerified("the call token", verified.Refusal.Value),
            { Claims: { IsNobody: false } claims } when claims.TenantId == household => new HouseholdProven.Household(household),
            _ => Unproven("the call token acts for another household than the server's")
        };
    }

    // Null for the agent's own token for the configuration.
    private async Task<HouseholdProven.Refused?> AgentsOwnAsync(HouseholdConfigQuery query, CancellationToken ct)
    {
        var verified = await _agent.VerifyAsync(query.CallToken, TokenAudiences.HouseholdConfiguration, ct);
        return verified.IsVerified ? null : NotVerified("the agent's token for the configuration", verified.Refusal.Value);
    }

    // Signed for the server asking: a token the agent signed for another server is that server's.
    private async Task<HouseholdProven> CallTokenAsync(string token, IReadOnlyList<string> callers, CancellationToken ct)
    {
        var refusal = TokenRefusal.WrongAudience;
        // A loop for the early return: the first of the asker's names the token was signed for is it.
        foreach (var caller in callers)
        {
            var verified = await _agent.VerifyAsync(token, TokenAudiences.CallTo(ServerAddress.Named(caller)), ct);
            if (verified.IsVerified)
            {
                return HouseholdOf(verified.Claims);
            }

            refusal = verified.Refusal.Value;
        }

        return NotVerified("the call token", refusal);
    }

    // The agent signs one for whatever a person's turn writes, and it proves their household to the server that
    // keeps that kind of thing: a watch's or a login's handed on by the scheduling server proves nothing here.
    private async Task<HouseholdProven> DelegationAsync(string delegation, IReadOnlyList<string> kept, CancellationToken ct)
    {
        var verified = await _agent.VerifyAsync<Delegation>(delegation, TokenAudiences.Delegation, ct);
        return verified switch
        {
            { IsVerified: false } => NotVerified("the delegation", verified.Refusal.Value),
            { Claims: var claims } when kept.Contains(claims.Kind) => HouseholdOf(claims),
            _ => Unproven($"the delegation is for a {verified.Claims.Kind}, which the asker keeps none of")
        };
    }

    private async Task<HouseholdProven> AssertionAsync(string assertion, IReadOnlyList<string> callers, CancellationToken ct)
    {
        var verified = await _accounts.VerifyAsync(assertion, TokenAudiences.Assertion, ct);
        if (!verified.IsVerified)
        {
            return NotVerified("the assertion", verified.Refusal.Value);
        }

        return callers.Any(caller => InternalCallers.AssertionChannelOf(caller) == verified.Claims.ChannelId)
            ? HouseholdOf(verified.Claims)
            : Unproven($"the assertion is for the {verified.Claims.ChannelId} channel, which is not the asker's");
    }

    private static HouseholdProven HouseholdOf(IdentityClaims claims) =>
        claims is { IsNobody: false, TenantId.Length: > 0 }
            ? new HouseholdProven.Household(claims.TenantId)
            : Unproven("the proof names nobody, so no household");

    // A proof this service had no keys to check may be a good one: that is an outage of its own, and a reader told
    // "unproven" goes on without the household's configuration as if it had none.
    private static HouseholdProven.Refused NotVerified(string proof, TokenRefusal refusal) =>
        refusal == TokenRefusal.KeysUnavailable
            ? Refused(StatusCodes.Status503ServiceUnavailable, HouseholdConfigRefusal.KeysUnavailable,
                $"the keys that check {proof} could not be fetched")
            : Unproven($"{proof} is {refusal}");

    private static HouseholdProven.Refused BadQuery(string detail) =>
        Refused(StatusCodes.Status400BadRequest, HouseholdConfigRefusal.BadQuery, detail);

    private static HouseholdProven.Refused Unproven(string detail) =>
        Refused(StatusCodes.Status404NotFound, HouseholdConfigRefusal.Unproven, detail);

    private static HouseholdProven.Refused Refused(int status, HouseholdConfigRefusal reason, string detail) =>
        new(status, new HouseholdConfigRefused(reason, detail));
}