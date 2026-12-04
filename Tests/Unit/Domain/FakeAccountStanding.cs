using Domain.Contracts;
using Domain.DTOs.Channel;
using Microsoft.Agents.AI;

namespace Tests.Unit.Domain;

// The household's word on who the agent may act for, as its agent view would say it: the accounts
// listed are disabled, everyone else is in good standing, and a standing that cannot be read throws.
internal sealed class FakeAccountStanding(params Account[] disabled) : IAccountStanding
{
    public bool Unreadable { get; init; }

    public Task<AccountStanding> StandingAsync(Account account, CancellationToken ct) =>
        Unreadable
            ? throw new HttpRequestException("the accounts service could not be reached")
            : Task.FromResult(disabled.Contains(account) ? AccountStanding.Disabled : AccountStanding.Active);
}