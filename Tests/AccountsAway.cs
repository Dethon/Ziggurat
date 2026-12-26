using Domain.Exceptions;
using Infrastructure.Clients.Accounts;
using Tests.Integration.Fixtures;

namespace Tests;

// The accounts service while it cannot be asked.
internal static class AccountsAway
{
    // What a stand-in for one of its clients throws: the one way they all fail, whatever kept the answer away
    // (AccountsAwayTests).
    public static AccountsUnavailableException Failure() =>
        new("The accounts service could not be asked: connection refused", new HttpRequestException("connection refused"));

    // The clients' own HttpClient against a service that takes every call and answers none.
    public static HttpClient Silent() =>
        new(new NeverAnswers()) { BaseAddress = new Uri(DeadEnd.Url()), Timeout = TimeSpan.FromMilliseconds(50) };

    // The real reader of the household configuration, waiting on that service.
    public static HouseholdConfigurationClient SilentHouseholds() =>
        new(Silent(), "credential", agentToken: null, redis: null, TimeProvider.System, TimeSpan.FromMinutes(1));
}