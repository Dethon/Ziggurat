using Domain.DTOs.Channel;

namespace Domain.Contracts;

// How the chat hub keeps a connection's person vouched for: asked for the session the connection
// signed in with, the accounts service answers how that session stands (SessionStanding), its person with a
// fresh assertion for the hub's channel while it lives — so a session
// revoked elsewhere starts no further turn on a connection still open. Asked with the hub's own
// credential, which may ask this and nothing else; a service that could not be asked is an
// AccountsUnavailableException, so an outage is never taken for a revocation.
public interface ISessionAccounts
{
    Task<SessionStanding> SessionAsync(string userId, string sessionId, CancellationToken ct);
}