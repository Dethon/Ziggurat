using Domain.Apps;
using Domain.DTOs.Channel;
using Domain.Exceptions;
using Domain.Security;
using Infrastructure.Clients.Accounts;
using Microsoft.Extensions.Logging;

namespace McpServerApps.Serving;

// Whether an accounts session still stands for this person, asked of the accounts service now: the one way
// this server goes on acting for somebody once their page's own assertion has aged, or with no page at all.
// What was kept says only whom and what to ask about; the fresh assertion, verified and naming the same
// person and session, is what is believed. What an answer costs is the caller's.
public sealed class SessionRenewals(IAppSignIns accounts, AssertionVerifier verifier, ILogger<SessionRenewals> logger)
{
    public async Task<SessionRenewal> RenewAsync(Account person, string sessionId, CancellationToken ct)
    {
        SessionStanding standing;
        try
        {
            standing = await accounts.RenewAsync(person.UserId, sessionId, ct);
        }
        catch (AccountsUnavailableException ex)
        {
            logger.LogWarning(ex, "Could not renew a session of account {UserId}; nothing is done on it until it can be", person.UserId);
            return new SessionRenewal.Unchecked();
        }

        return standing switch
        {
            SessionStanding.Live { Person.Assertion: var assertion } => await ProvenAsync(person, sessionId, assertion, ct),
            SessionStanding.Suspended => new SessionRenewal.Suspended(),
            _ => new SessionRenewal.Ended()
        };
    }

    private async Task<SessionRenewal> ProvenAsync(Account person, string sessionId, string assertion, CancellationToken ct)
    {
        // Refused here is a forgery, a clock or keys that cannot be fetched: nothing to end the session over.
        if (await verifier.VerifyAsync(assertion, AppChannels.Apps, ct) is not { } named)
        {
            return new SessionRenewal.Unchecked();
        }

        if (new Account(named.TenantId, named.UserId) != person || named.SessionId != sessionId)
        {
            logger.LogWarning("A renewal of a session of account {UserId} named somebody else", person.UserId);
            return new SessionRenewal.SomebodyElses();
        }

        return new SessionRenewal.Live(assertion);
    }
}

public abstract record SessionRenewal
{
    public sealed record Live(string Assertion) : SessionRenewal;

    // Signed out, revoked, or its person disabled.
    public sealed record Ended : SessionRenewal;

    // It stands, and its household is let in nowhere until it is resumed.
    public sealed record Suspended : SessionRenewal;

    public sealed record SomebodyElses : SessionRenewal;

    // Nobody could say just now: an outage is no sign-out.
    public sealed record Unchecked : SessionRenewal;
}