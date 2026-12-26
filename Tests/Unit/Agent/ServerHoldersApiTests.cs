using System.Net;
using Agent.App;
using Domain.DTOs.Tunnel;
using Domain.Security;
using Infrastructure.Clients.Accounts;
using Infrastructure.Tunnels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Tests.Unit.Agent;

// The key commands ask the agent who holds a server of a name, which is the accounts service's to say.
public class ServerHoldersApiTests
{
    private const string Secret = "agent-api-secret";

    // An outage said as one: a command that took it for a fault of the agent's, or for nobody, would retire a key
    // that some server's delegations still need.
    [Fact]
    public async Task WhileTheAccountsServiceDoesNotAnswer_TheCommandIsToldSo()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services
            .AddSingleton<TunnelRegistry>().AddSingleton<TunnelListing>().AddSingleton<TunnelForwarder>()
            .AddSingleton(new TunnelCredentialClient(AccountsAway.Silent(), Secret));
        await using var app = builder.Build();
        app.MapConnectedServers(Secret);
        await app.StartAsync();
        using var command = app.GetTestClient();
        command.DefaultRequestHeaders.Add("Authorization", SharedSecret.Header(Secret));

        var response = await command.GetAsync(ConnectedServers.Holders("homeassistant"));

        var said = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.BadGateway, said);
        said.ShouldContain("who holds homeassistant");
    }
}