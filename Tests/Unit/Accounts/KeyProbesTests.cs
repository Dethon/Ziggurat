using Accounts.Keys;
using Accounts.Settings;
using Domain.DTOs.Household;
using Shouldly;

namespace Tests.Unit.Accounts;

public class KeyProbesTests
{
    // A provider whose connection is reset is one that could not be asked, however HttpClient reports it.
    [Fact]
    public async Task AProviderWhoseConnectionFailsBare_CouldNotBeAsked()
    {
        var probe = new OpenRouterKeyProbe(new OneClient(new FailsBare()), new AccountsSettings());

        (await probe.ProbeAsync(new OpenRouterKey("sk-or-v1-key"), CancellationToken.None))
            .ShouldBeOfType<KeyProbeOutcome.Unreachable>();
    }

    private sealed class OneClient(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}