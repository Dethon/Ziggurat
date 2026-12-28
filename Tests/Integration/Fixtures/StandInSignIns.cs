using System.Collections.Concurrent;
using Domain.Apps;
using Domain.DTOs.Channel;
using Domain.Security;
using Infrastructure.Clients.Accounts;

namespace Tests.Integration.Fixtures;

// The accounts service's session refresh, as the apps server asks it for the fixture's people: every
// session lives until a test says otherwise, vouched for by the suite's own signed assertion.
public sealed class StandInSignIns(TimeProvider clock) : IAppSignIns
{
    private static readonly IReadOnlyList<Account> _people = [AppsServer.Her, AppsServer.Him, AppsServer.Neighbour];
    private readonly ConcurrentDictionary<string, byte> _ended = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Account> _given = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<(string UserId, string SessionId)> _renewed = new();

    // Every renewal fails as an accounts service that cannot be asked does.
    public volatile bool Down;

    public volatile bool Suspended;

    // Every renewal answers this person, whoever's session was asked about.
    public volatile Account? Names;

    public IReadOnlyList<(string UserId, string SessionId)> Renewed => [.. _renewed];

    // Run as each renewal is asked: what changes while something is being judged.
    public Func<Task>? Renewing { get; set; }

    public void End(string sessionId) => _ended[sessionId] = 0;

    // This session's renewal names somebody else from now on.
    public void GiveTo(string sessionId, Account person) => _given[sessionId] = person;

    public void Restore(string sessionId)
    {
        _ended.TryRemove(sessionId, out _);
        _given.TryRemove(sessionId, out _);
    }

    public Task<ResolvedAccount?> RedeemAsync(string code, string origin, CancellationToken ct) =>
        Task.FromResult<ResolvedAccount?>(null);

    public async Task<SessionStanding> RenewAsync(string userId, string sessionId, CancellationToken ct)
    {
        _renewed.Enqueue((userId, sessionId));
        await (Renewing?.Invoke() ?? Task.CompletedTask);
        if (Down)
        {
            throw AccountsAway.Failure();
        }

        var person = Names ?? _given.GetValueOrDefault(sessionId) ?? _people.Single(p => p.UserId == userId);
        if (_ended.ContainsKey(sessionId))
        {
            return new SessionStanding.Ended();
        }

        var vouched = new ResolvedAccount(person, "Someone",
            TestAssertions.Of(person, AppChannels.Apps, now: clock.GetUtcNow(), sessionId: sessionId));
        return Suspended ? new SessionStanding.Suspended(vouched) : new SessionStanding.Live(vouched);
    }
}