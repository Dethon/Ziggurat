using System.Diagnostics;
using Domain.DTOs.Tunnel;
using Domain.Security.Signing;
using Infrastructure.Agents;
using Infrastructure.Agents.Mcp;
using Infrastructure.Tunnels;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;
using Xunit.Abstractions;

namespace Tests.Integration.Tunnels;

// The drop that leaves a server the least time: the relay knows of it at once, and its wait begins, while
// the server is told nothing and has to find out by its own pings. Every timing is a deployment's, and
// real: a WebSocket's pings go by the system's clock, and are looked at only every quarter of the shorter
// of their two settings, so that each of the two can be that much late.
public class TunnelOneSidedDropTests(RedisFixture redis, ITestOutputHelper output)
    : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private const string AgentCredential = "agent-credential";

    private readonly string _keyDirectory = Path.Combine(Path.GetTempPath(), "tunnel-tests", Guid.NewGuid().ToString("N"));
    private AccountsServer _accounts = null!;
    private RelayHost _relay = null!;
    private SigningKeyStore _keys = null!;
    private string _household = null!;

    public async Task InitializeAsync()
    {
        _accounts = await AccountsServer.StartAsync(s => s with
        {
            Callers = new Dictionary<string, string> { ["agent"] = AgentCredential },
            Redis = new() { ConnectionString = redis.ConnectionString }
        });
        _household = (await _accounts.MintOperatorAsync("Fran")).TenantId;
        _keys = SigningKeyStore.Open(new SigningKeySettings { KeyDirectory = _keyDirectory });
        _relay = await RelayHost.StartAsync(
            _accounts, AgentCredential, redis.ConnectionString, _keys, new RecordingMetricsPublisher(),
            tunnel: new TunnelSettings());
    }

    public async Task DisposeAsync()
    {
        await _relay.DisposeAsync();
        await _accounts.DisposeAsync();
        Directory.Delete(_keyDirectory, recursive: true);
    }

    // A server looks at its pings every five seconds from when it connected, so how long it takes depends
    // on where between two looks it last heard from the relay: one server for each second of them.
    //
    // It is a deployment's own time, and twelve seconds are all it has to spare: a machine that stood still for
    // thirteen of them (once, for two suites at once) says nothing either way, so it is read off a round without.
    [Fact]
    public async Task AServerToldNothing_OfADropTheRelayKnowsOfAtOnce_IsStillInTime() =>
        (await LatencyBudget.HoldsOnceAsync(async () =>
        {
            var round = Guid.NewGuid().ToString("N")[..6];
            var paused = await Task.WhenAll(Enumerable.Range(0, 5).Select(
                i => PausedForAsync($"vault-{round}-{i}", TimeSpan.FromSeconds(i + 0.2))));

            output.WriteLine($"carried on after {string.Join(", ", paused.Select(p => p is { } after ? $"{after.TotalSeconds:0.0} s" : "never"))}");
            // Any sooner and it was told, which is not this drop.
            paused.ShouldAllBe(p => p == null || p > TimeSpan.FromSeconds(40));
            return paused.All(p => p is not null);
        })).ShouldBeTrue("the server is back before the relay gives it up");

    // Null where the relay gave it up first.
    private async Task<TimeSpan?> PausedForAsync(string name, TimeSpan heardFromAfter)
    {
        var deployed = new TunnelSettings();
        var credential = (await _accounts.MintTunnelCredentialAsync(_household, name)).Credential;
        await using var link = new CuttableLink(_relay.Port);
        await using var server = await TunnelledServer.StartAsync(
            link.Hub, credential, name,
            tunnel: settings => settings with
            {
                ReconnectAfter = deployed.ReconnectAfter,
                ReconnectAtMost = deployed.ReconnectAtMost
            });
        await Eventually.Until(
            () => server.IsAdmitted && _relay.Registry.Find(_household, name) is not null, $"{name}'s tunnel opens");
        var opening = _relay.Registry.Find(_household, name)!;
        await using var agent = await McpClientManager.CreateAsync(
            "jonas", "fran", "test", [_relay.OwnServers.Resolve(_household, name)!], new McpClientHandlers(),
            callTokens: new CallTokens(_keys, TimeProvider.System));
        var held = agent.Tools.OfType<AIFunction>().Single(t => t.Name == $"mcp__{name}__held");

        // The call is the last the server hears, so it waits as long as it ever does before it pings.
        await Task.Delay(heardFromAfter);
        var call = Guid.NewGuid().ToString("N");
        var answer = held.InvokeAsync(new AIFunctionArguments { ["call"] = call }).AsTask();
        await Eventually.Until(() => HeldTools.Runs(call) == 1, "the call reaches the server");

        var since = Stopwatch.GetTimestamp();
        link.CutAtTheHub();
        await Eventually.Until(() => opening.IsPaused, "the relay knows at once");
        Stopwatch.GetElapsedTime(since).ShouldBeLessThan(TimeSpan.FromSeconds(10));
        // It is written to a connection that is gone, and the server does not know it.
        HeldTools.Release(call);

        var answered = (await answer.WaitAsync(deployed.ResumeWait + TimeSpan.FromSeconds(30)))!.ToString()!;
        var paused = Stopwatch.GetElapsedTime(since);
        if (opening.Closed.IsCancellationRequested && paused >= deployed.ResumeWait)
        {
            return null;
        }

        answered.ShouldContain($"finished {call}");
        HeldTools.Runs(call).ShouldBe(1);
        _relay.Registry.Find(_household, name).ShouldBeSameAs(opening);
        opening.Closed.IsCancellationRequested.ShouldBeFalse();
        return paused;
    }
}