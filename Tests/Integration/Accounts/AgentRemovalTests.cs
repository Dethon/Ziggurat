using System.Net;
using System.Net.Http.Json;
using Agent.App;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Admin;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.Sugary;
using Domain.Security.Signing;
using Infrastructure.Agents.Mcp;
using Infrastructure.Clients.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Integration.Tunnels;
using Tests.Unit;

namespace Tests.Integration.Accounts;

// What still needs an agent is asked of whoever keeps it before the agent is removed: a watch left behind
// stayed armed, counted each fire as delivered, and the agent refused it with only the errors page told.
// The watches are the real servers', read by the agent over the connections it holds to them.
public sealed class AgentRemovalTests(RedisFixture redis) : IClassFixture<RedisFixture>
{
    private const string AgentCredential = "agent-credential";

    [Fact]
    public async Task AnAgentWithGlucoseWatches_IsNotRemoved_AndSaysWhy()
    {
        await using var sugary = await SugaryServer.StartAsync();
        await using var agent = await AgentHost.StartAsync(await sugary.AgentAsync());
        await using var accounts = await AccountsAsync(agent.Url);
        var (casa, ana) = await accounts.SeedHouseholdAsync("Casa", "Ana");
        var (otra, bea) = await accounts.SeedHouseholdAsync("Otra", "Bea");
        await UsesSugaryAsync(accounts, ana);
        var admin = await OwnerWithChefAsync(accounts, ana);
        var watches = sugary.Services.GetRequiredService<IGlucoseWatches>();
        await watches.AddAsync(new Account(casa, ana), Glucose("low", ana, "jonas-2"), CancellationToken.None);
        await watches.AddAsync(new Account(casa, ana), Glucose("high", ana, "jonas-2"), CancellationToken.None);
        await watches.AddAsync(new Account(casa, ana), Glucose("plain", ana, "jonas"), CancellationToken.None);
        await watches.AddAsync(new Account(otra, bea), Glucose("theirs", bea, "jonas-2"), CancellationToken.None);
        await watches.AddAsync(new Account(otra, bea), Glucose("also-theirs", bea, "sugary"), CancellationToken.None);

        await RefusedAsync(admin, "jonas-2", HttpStatusCode.BadRequest,
            "Chef runs 2 watches on glucose, so it stays: ask whoever set each one up to delete it first, and to have another agent write it again if it is still wanted.");

        await RemovedAsync(admin, "sugary");
        await watches.RemoveAsync(new Account(casa, ana), "low", CancellationToken.None);
        await watches.RemoveAsync(new Account(casa, ana), "high", CancellationToken.None);
        await RemovedAsync(admin, "jonas-2");
    }

    // Written by the household's own turn through its own tunnel; another household's home holds one for an
    // agent of the same id.
    [Fact]
    public async Task AnAgentWithAWatchOnTheHome_IsNotRemoved_AndSaysWhy()
    {
        await using var agent = await AgentHost.StartAsync();
        await using var accounts = await AccountsAsync(agent.Url);
        var (casa, ana) = await accounts.SeedHouseholdAsync("Casa", "Ana");
        var (otra, bea) = await accounts.SeedHouseholdAsync("Otra", "Bea");
        var admin = await OwnerWithChefAsync(accounts, ana);
        var theirAdmin = await OwnerWithChefAsync(accounts, bea);
        await using var relay = await RelayHost.StartAsync(accounts, AgentCredential, redis.ConnectionString,
            TestSigningKeys.Store(TestSigningKeys.Agent), new RecordingMetricsPublisher());
        await using var tunnelled = await TunnelledAgent.StartAsync(relay, TunnelledAgent.Endpoint("homeassistant"));
        var casas = await accounts.MintTunnelCredentialAsync(casa, "homeassistant");
        await using var home = await TunnelledHomeAssistant.StartAsync(relay.Hub, casas.Credential);
        await using var theirs = await TunnelledHomeAssistant.StartAsync(
            relay.Hub, (await accounts.MintTunnelCredentialAsync(otra, "homeassistant")).Credential);
        await Eventually.Until(
            () => tunnelled.ConnectionOf("homeassistant", casa) is { IsConnected: true }
                  && tunnelled.ConnectionOf("homeassistant", otra) is { IsConnected: true },
            "both households' homes are connected");
        agent.Channels.Add(tunnelled.ConnectionOf("homeassistant", otra)!);
        await TunnelledHomeAssistant.WriteWatchAsync(
            relay, new Account(otra, bea), TunnelledHomeAssistant.LauraWatch(["voice"]), CancellationToken.None, "jonas-2");

        // No connection to Casa's home yet, as before its first tunnel since the agent started.
        await RefusedAsync(admin, "jonas-2", HttpStatusCode.ServiceUnavailable,
            "Chef was not removed: whether it still runs watches on the home could not be checked right now. The household's Home Assistant server has to be connected.");

        agent.Channels.Add(tunnelled.ConnectionOf("homeassistant", casa)!);
        await RemovedAsync(admin, "sugary");
        await RefusedAsync(theirAdmin, "jonas-2", HttpStatusCode.BadRequest,
            "Chef runs 1 watch on the home, so it stays: ask it to delete each one first, and another agent to write again any still wanted.");
        await theirs.DisposeAsync();
        await Eventually.Until(() => !tunnelled.ConnectionOf("homeassistant", otra)!.IsConnected, "Otra's home is gone");
        await RefusedAsync(theirAdmin, "jonas-2", HttpStatusCode.ServiceUnavailable);
        await RemovedAsync(admin, "jonas-2");
    }

    // A household holding no credential for a home, or none any more, keeps nothing there to ask about.
    [Fact]
    public async Task AHouseholdWhoseHomeAssistantWasRevoked_CountsNone()
    {
        await using var accounts = await AccountsAsync(DeadEnd.Url());
        var (casa, ana) = await accounts.SeedHouseholdAsync("Casa", "Ana");
        var admin = await OwnerWithChefAsync(accounts, ana);
        var credential = await accounts.MintTunnelCredentialAsync(casa, "homeassistant");
        await RefusedAsync(admin, "jonas-2", HttpStatusCode.ServiceUnavailable);

        await admin.PostAsync(AdminProtocol.RevokeServerCredential(credential.Id));

        await RemovedAsync(admin, "jonas-2");
    }

    // The agent down, and one whose answer names no count.
    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("""{"count":null}""")]
    public async Task WhileSugaryCannotBeAsked_AnAgentIsNotRemoved_AndSaysWhy(string? answer)
    {
        await using var agent = answer is null ? null : await AgentHost.AnsweringAsync(answer);
        await using var accounts = await AccountsAsync(agent?.Url ?? DeadEnd.Url());
        var (_, ana) = await accounts.SeedHouseholdAsync("Casa", "Ana");
        await UsesSugaryAsync(accounts, ana);
        var admin = await OwnerWithChefAsync(accounts, ana);

        await RefusedAsync(admin, "jonas-2", HttpStatusCode.ServiceUnavailable,
            "Chef was not removed: whether it still runs watches on glucose could not be checked right now.");
    }

    // Its watches judge nothing there, and none of its agents reaches them to delete one.
    [Fact]
    public async Task AHouseholdWithoutSugary_CountsNone()
    {
        await using var accounts = await AccountsAsync(DeadEnd.Url());
        var (_, ana) = await accounts.SeedHouseholdAsync("Casa", "Ana");
        await UsesSugaryAsync(accounts, ana);
        var admin = await OwnerWithChefAsync(accounts, ana);
        await admin.PutAsync(AdminProtocol.Features, new FeaturesSection { Sugary = false });

        await RemovedAsync(admin, "jonas-2");
    }

    private Task<AccountsServer> AccountsAsync(string agentUrl) => AccountsServer.StartAsync(s => s with
    {
        Callers = new Dictionary<string, string> { ["agent"] = AgentCredential },
        Redis = new() { ConnectionString = redis.ConnectionString },
        AgentUrl = agentUrl
    });

    private static Task UsesSugaryAsync(AccountsServer accounts, string userId) =>
        accounts.ChangeAsync(db => db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(set => set.SetProperty(u => u.UsesSugary, true)));

    private static async Task<AccountsServer.AdminClient> OwnerWithChefAsync(AccountsServer accounts, string owner)
    {
        var admin = accounts.Admin(await accounts.MintSessionAsync(owner));
        (await admin.PostAsync(AdminProtocol.Agents, new AgentAddition("jonas", "Chef"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        return admin;
    }

    private static StoredGlucoseWatch Glucose(string id, string person, string agentId) => new()
    {
        Id = id, SubjectUserId = person, WriterUserId = person, AgentId = agentId, CreatedAt = DateTimeOffset.UtcNow,
        Spec = """{"name":"Low","triggers":[{"trigger":"glucose","below":70}],"effects":[{"kind":"prompt","prompt":"Tell them."}]}"""
    };

    private static Task<HttpResponseMessage> RemoveAsync(AccountsServer.AdminClient admin, string agentId) =>
        admin.SendAsync(new HttpRequestMessage(HttpMethod.Delete, AdminProtocol.Agent(agentId)));

    private static async Task RefusedAsync(
        AccountsServer.AdminClient admin, string agentId, HttpStatusCode status, string? message = null)
    {
        var refused = await RemoveAsync(admin, agentId);

        refused.StatusCode.ShouldBe(status, await refused.Content.ReadAsStringAsync());
        if (message is not null)
        {
            (await refused.Content.ReadFromJsonAsync<AdminRefusal>())!.Message.ShouldBe(message);
        }

        (await AgentIdsAsync(admin)).ShouldContain(agentId);
    }

    private static async Task RemovedAsync(AccountsServer.AdminClient admin, string agentId)
    {
        var removed = await RemoveAsync(admin, agentId);

        removed.StatusCode.ShouldBe(HttpStatusCode.OK, await removed.Content.ReadAsStringAsync());
        (await AgentIdsAsync(admin)).ShouldNotContain(agentId);
    }

    private static async Task<IReadOnlyList<string>> AgentIdsAsync(AccountsServer.AdminClient admin) =>
        [.. (await (await admin.GetAsync(AdminProtocol.Agents)).Content.ReadFromJsonAsync<AdminAgents>())!.Agents.Select(a => a.Id)];

    // The agent's own route, over the channel connections a test gives it.
    private sealed class AgentHost(WebApplication app, int port, LiveConnectionSet<IChannelConnection> channels) : IAsyncDisposable
    {
        public string Url => $"http://localhost:{port}";

        public LiveConnectionSet<IChannelConnection> Channels => channels;

        public static Task<AgentHost> StartAsync(params IChannelConnection[] connected) =>
            StartAsync(connected, app => app.MapAgentFires(AgentCredential));

        public static Task<AgentHost> AnsweringAsync(string json) => StartAsync([], app =>
            app.MapGet($"{AgentFires.Path}/{{**rest}}", () => Results.Text(json, "application/json")));

        private static async Task<AgentHost> StartAsync(IReadOnlyList<IChannelConnection> connected, Action<WebApplication> routes)
        {
            var channels = new LiveConnectionSet<IChannelConnection>(connected);
            var (port, app) = await TestPort.StartWebAsync(port =>
            {
                var builder = WebApplication.CreateBuilder();
                builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
                builder.Services.AddSingleton<IConnectionSet<IChannelConnection>>(channels).AddSingleton<AgentFireCounter>();
                var built = builder.Build();
                routes(built);
                return built;
            });
            return new AgentHost(app, port, channels);
        }

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync();
            await app.DisposeAsync();
            TestPort.Release(port);
        }
    }
}