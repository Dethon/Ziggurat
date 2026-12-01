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

namespace Tests.Integration.Tunnels;

// A tunnel whose connection drops and comes back: the same opening, the same generation, and every call
// in it goes on as though nothing had happened but a wait. The relay, the server and the agent's client
// are the real things, with a network between them that the test cuts.
public class TunnelResumeTests(RedisFixture redis) : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private const string AgentCredential = "agent-credential";
    private const string ServerName = "vault";

    private static readonly TimeSpan _promptly = TimeSpan.FromSeconds(30);

    private readonly string _keyDirectory = Path.Combine(Path.GetTempPath(), "tunnel-tests", Guid.NewGuid().ToString("N"));
    private AccountsServer _accounts = null!;
    private SigningKeyStore _keys = null!;
    private string _household = null!;
    private string _credential = null!;

    public async Task InitializeAsync()
    {
        _accounts = await AccountsServer.StartAsync(s => s with
        {
            Callers = new Dictionary<string, string> { ["agent"] = AgentCredential },
            Redis = new() { ConnectionString = redis.ConnectionString }
        });
        _household = (await _accounts.MintOperatorAsync("Fran")).TenantId;
        _credential = (await _accounts.MintTunnelCredentialAsync(_household, ServerName)).Credential;
        _keys = SigningKeyStore.Open(new SigningKeySettings { KeyDirectory = _keyDirectory });
    }

    public async Task DisposeAsync()
    {
        await _accounts.DisposeAsync();
        Directory.Delete(_keyDirectory, recursive: true);
    }

    public enum Drop
    {
        Reset,
        Silent,
        PartwayThroughAMessage
    }

    [Theory]
    [InlineData(Drop.Reset)]
    [InlineData(Drop.Silent)]
    [InlineData(Drop.PartwayThroughAMessage)]
    public async Task ARunningCall_FinishesOnceAndOnTheSameOpening_HoweverItsConnectionDrops(Drop drop)
    {
        await using var relay = await StartRelayAsync();
        await using var link = new CuttableLink(relay.Port);
        await using var server = await StartServerAsync(link);
        var opening = await OpenedAsync(relay, server);
        await using var agent = await DialAsync(relay);
        var call = Guid.NewGuid().ToString("N");
        var answer = CallAsync(agent, "held", call);
        await Eventually.Until(() => HeldTools.Runs(call) == 1, "the call reaches the server");
        var made = link.Made;

        switch (drop)
        {
            case Drop.Reset:
                link.Cut();
                break;
            case Drop.Silent:
                link.Silence();
                break;
            case Drop.PartwayThroughAMessage:
                // Enough for the head of the next message and not for the rest of it.
                link.CutAfter(40);
                _ = CallAsync(agent, "who", null);
                break;
        }

        await Eventually.Until(() => link.Made > made, "the server connects again");
        HeldTools.Release(call);

        (await answer.WaitAsync(_promptly)).ShouldContain($"finished {call}");
        HeldTools.Runs(call).ShouldBe(1);
        HeldTools.WasCancelled(call).ShouldBeFalse();
        relay.Registry.Find(_household, ServerName).ShouldBeSameAs(opening);
        opening.Closed.IsCancellationRequested.ShouldBeFalse();
        (await CallAsync(agent, "who", null).WaitAsync(_promptly)).ShouldNotContain("offline");
    }

    // Each end waits for itself, from when it notices: the relay's calls end as a server gone offline,
    // and the tunnel is gone.
    [Fact]
    public async Task ATunnelNobodyCarriesOnInTime_ClosesAtTheRelay()
    {
        var clock = new ArmedClock();
        await using var relay = await StartRelayAsync(clock: clock);
        await using var link = new CuttableLink(relay.Port);
        await using var server = await StartServerAsync(link);
        var opening = await OpenedAsync(relay, server);
        await using var agent = await DialAsync(relay);
        var call = Guid.NewGuid().ToString("N");
        var answer = CallAsync(agent, "held", call);
        await Eventually.Until(() => HeldTools.Runs(call) == 1, "the call reaches the server");

        link.Down = true;
        link.Cut();
        await clock.WaitUntilArmedAsync(_wait);
        clock.Advance(_wait - TimeSpan.FromSeconds(1));
        await Eventually.Settle();
        opening.IsPaused.ShouldBeTrue();
        answer.IsCompleted.ShouldBeFalse("it waits the whole time");
        clock.Advance(TimeSpan.FromSeconds(1));

        (await answer.WaitAsync(_promptly)).ShouldContain("went offline");
        await Eventually.Until(() => relay.Registry.Open.Count == 0, "the tunnel is let go");
        HeldTools.Release(call);
    }

    // And the server's end what it was running, even though the relay never says anything. What it opens
    // once it is back is a new tunnel, and the one that dropped is replaced.
    [Fact]
    public async Task ATunnelNobodyCarriesOnInTime_ClosesAtTheServer()
    {
        var clock = new ArmedClock();
        await using var relay = await StartRelayAsync();
        await using var link = new CuttableLink(relay.Port);
        await using var server = await StartServerAsync(link, clock);
        var opening = await OpenedAsync(relay, server);
        await using var agent = await DialAsync(relay);
        var call = Guid.NewGuid().ToString("N");
        var answer = CallAsync(agent, "held", call);
        await Eventually.Until(() => HeldTools.Runs(call) == 1, "the call reaches the server");

        link.Down = true;
        link.Cut();
        await clock.WaitUntilArmedAsync(_wait);
        HeldTools.WasCancelled(call).ShouldBeFalse();
        clock.Advance(_wait);
        await Eventually.Until(() => HeldTools.WasCancelled(call), "the server ends what it was running");

        link.Down = false;
        await Eventually.Until(
            () =>
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                return relay.Registry.Find(_household, ServerName) is { } now && now.Generation > opening.Generation;
            },
            "the server opens a new tunnel");
        (await answer.WaitAsync(_promptly)).ShouldContain("went offline");
        HeldTools.Runs(call).ShouldBe(1);
    }

    // A server that is stopping says so as its stop begins, ahead of whatever else waits for the calls
    // it is running, and nothing waits for it to come back.
    [Fact]
    public async Task AServerThatStops_EndsItsCallsAtOnce()
    {
        await using var relay = await StartRelayAsync();
        await using var link = new CuttableLink(relay.Port);
        await using var server = await StartServerAsync(link);
        var opening = await OpenedAsync(relay, server);
        await using var agent = await DialAsync(relay);
        using var watching = new CancellationTokenSource();
        var closed = ClosedAsync(relay.Registry, watching.Token);
        var call = Guid.NewGuid().ToString("N");
        var answer = CallAsync(agent, "held", call);
        await Eventually.Until(() => HeldTools.Runs(call) == 1, "the call reaches the server");

        var stopping = server.DisposeAsync().AsTask();

        (await answer.WaitAsync(_soon)).ShouldContain("went offline");
        (await closed.WaitAsync(_soon)).ShouldBe((opening, TunnelProtocol.Stopping));
        await stopping.WaitAsync(_soon);
        HeldTools.WasCancelled(call).ShouldBeTrue();
    }

    // With nobody to hear it, or while the tunnel is paused and there is nothing to say it on, the stop
    // is held up no longer than it takes to find that out.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AServerThatStopsWithNobodyToTell_IsNotHeldUp(bool paused)
    {
        await using var relay = await StartRelayAsync();
        await using var link = new CuttableLink(relay.Port);
        await using var server = await TunnelledServer.StartAsync(link.Hub, _credential, ServerName);
        await OpenedAsync(relay, server);
        await using var agent = await DialAsync(relay);
        var call = Guid.NewGuid().ToString("N");
        _ = CallAsync(agent, "held", call);
        await Eventually.Until(() => HeldTools.Runs(call) == 1, "the call reaches the server");

        if (paused)
        {
            link.Down = true;
            var made = link.Made;
            link.Cut();
            await Eventually.Until(() => link.Made > made, "the server has noticed, and tries again");
        }
        else
        {
            link.Silence();
        }

        await server.DisposeAsync().AsTask().WaitAsync(_soon);
        HeldTools.WasCancelled(call).ShouldBeTrue();
    }

    // Well short of a pause, or of what a host gives its requests to finish.
    private static readonly TimeSpan _soon = TimeSpan.FromSeconds(15);

    private static async Task<(OpenTunnel, string)> ClosedAsync(TunnelRegistry registry, CancellationToken ct)
    {
        await foreach (var change in registry.WatchAsync(ct))
        {
            if (change is TunnelClosed closed)
            {
                return (closed.Tunnel, closed.Reason);
            }
        }

        throw new InvalidOperationException("The registry stopped saying what changed.");
    }

    // A server that is down to its last attempt is still trying: while it may be carried on it is tried
    // at least every few seconds, where a tunnel that closed is left for up to a minute.
    [Fact]
    public async Task ATunnelWaitingToBeCarriedOn_IsTriedOften()
    {
        var clock = new ArmedClock();
        await using var relay = await StartRelayAsync();
        await using var link = new CuttableLink(relay.Port);
        await using var server = await TunnelledServer.StartAsync(
            link.Hub, _credential, ServerName, clock: clock, tunnel: Backoff);
        var opening = await OpenedAsync(relay, server);

        link.Down = true;
        link.Cut();
        await TriedAfterAsync(link, clock, 1, 2, 3, 3, 3);

        link.Down = false;
        await clock.WaitForLiveAsync(TimeSpan.FromSeconds(3));
        clock.Advance(TimeSpan.FromSeconds(3));
        await Eventually.Until(() => !opening.IsPaused, "the tunnel is carried on");
        relay.Registry.Find(_household, ServerName).ShouldBeSameAs(opening);
    }

    // Once its wait has run out a server is tried less and less often, starting from how often it was
    // tried while it waited. A backoff that grew unseen meanwhile left a server whose network was back a
    // second after its wait offline for another minute.
    [Fact]
    public async Task AServerWhoseWaitRanOut_IsTriedLessOften_FromHowOftenItWas()
    {
        var wait = TimeSpan.FromSeconds(10);
        var clock = new ArmedClock();
        await using var relay = await StartRelayAsync(wait: wait);
        await using var link = new CuttableLink(relay.Port);
        await using var server = await TunnelledServer.StartAsync(
            link.Hub, _credential, ServerName, clock: clock, tunnel: Backoff);
        var opening = await OpenedAsync(relay, server);

        link.Down = true;
        link.Cut();
        await TriedAfterAsync(link, clock, 1, 2, 3, 3);

        // Nine seconds in. The wait ends between two attempts, and the next one is made knowing it.
        await clock.WaitForLiveAsync(TimeSpan.FromSeconds(3));
        clock.Advance(TimeSpan.FromSeconds(1));
        await Eventually.Until(() => !clock.IsLive(wait), "the server's wait runs out");
        var made = link.Made;
        clock.Advance(TimeSpan.FromSeconds(2));
        await Eventually.Until(() => link.Made > made, "it tries once more when it was going to");

        await TriedAfterAsync(link, clock, 3, 6, 12);
        link.Down = false;
        await TriedAfterAsync(link, clock, 24);
        await Eventually.Until(
            () => relay.Registry.Find(_household, ServerName) is { } now && now != opening, "it opens a new tunnel");
    }

    // One that is never carried on has no such wait, and is backed off from as it always was.
    [Fact]
    public async Task ATunnelThatCannotBeCarriedOn_IsBackedOffFromAtOnce()
    {
        var clock = new ArmedClock();
        await using var relay = await StartRelayAsync();
        await using var link = new CuttableLink(relay.Port);
        await using var server = await TunnelledServer.StartAsync(
            link.Hub, _credential, ServerName, clock: clock, tunnel: settings => Backoff(settings) with { Protocol = 1 });
        await OpenedAsync(relay, server);

        link.Down = true;
        link.Cut();
        await TriedAfterAsync(link, clock, 1, 2, 4, 8, 16);
    }

    // No two of its waits are as long as anything else the server times by its clock.
    private static TunnelSettings Backoff(TunnelSettings settings) => settings with
    {
        ReconnectAfter = TimeSpan.FromSeconds(1),
        ReconnectAtMost = TimeSpan.FromMinutes(5),
        ResumeRetryAtMost = TimeSpan.FromSeconds(3)
    };

    private static async Task TriedAfterAsync(CuttableLink link, ArmedClock clock, params int[] waits)
    {
        foreach (var seconds in waits)
        {
            await clock.WaitForLiveAsync(TimeSpan.FromSeconds(seconds));
            var made = link.Made;
            clock.Advance(TimeSpan.FromSeconds(seconds));
            await Eventually.Until(() => link.Made > made, $"it tries again after {seconds} s");
        }
    }

    // A key that had not arrived when the connection dropped still arrives before the call signed with
    // it, wherever the two were when it did.
    [Fact]
    public async Task AKeyRotatedWhileTheTunnelIsPaused_ArrivesAheadOfTheCallItSigned()
    {
        await using var relay = await StartRelayAsync();
        await using var link = new CuttableLink(relay.Port);
        await using var server = await StartServerAsync(link);
        var opening = await OpenedAsync(relay, server);
        await using var agent = await DialAsync(relay);
        (await CallAsync(agent, "who", null)).ShouldContain("account");
        var before = _keys.CurrentKeyId;

        link.Down = true;
        link.Cut();
        await Eventually.Until(() => opening.IsPaused, "the relay notices");
        SigningKeyStore.Open(new SigningKeySettings { KeyDirectory = _keyDirectory }).Rotate();
        _keys.CurrentKeyId.ShouldNotBe(before);

        // Signed with the new key while nothing can arrive, on a connection of the tunnel's own pool.
        var tool = agent.Tools.OfType<AIFunction>().Single(t => t.Name == $"mcp__{ServerName}__who");
        var answer = tool.InvokeAsync(new AIFunctionArguments()).AsTask();
        await Eventually.Settle();
        link.Down = false;

        (await answer.WaitAsync(_promptly))!.ToString()!.ShouldContain("account");
        relay.Registry.Find(_household, ServerName).ShouldBeSameAs(opening);
    }

    // However often it drops, neither end is left with anything of the times before.
    [Fact]
    public async Task ATunnelThatHasDroppedOftenAndClosed_LeavesNothingBehind()
    {
        var clock = new ArmedClock();
        await using var echo = new EchoListener();
        await using var relay = await StartRelayAsync(clock: clock);
        await using var link = new CuttableLink(relay.Port);
        await using var server = await StartServerAsync(link, elsewhere: new Dictionary<string, int> { ["echo"] = echo.Port });
        var opening = await OpenedAsync(relay, server);

        for (var i = 0; i < 25; i++)
        {
            await using var stream = await opening.OpenStreamAsync("echo", CancellationToken.None);
            await stream.WriteAsync(new byte[10_000]);
            var made = link.Made;
            link.Cut();
            await Eventually.Until(() => link.Made > made, "the server connects again");
            await stream.ReadExactlyAsync(new byte[10_000]).AsTask().WaitAsync(_promptly);
        }

        await Eventually.Until(() => !opening.IsPaused && opening.OpenStreams == 0, "every stream is let go");
        clock.IsLive(_wait).ShouldBeFalse("no pause is still being timed");
        relay.Registry.Open.ShouldBe([opening]);
        await Eventually.Until(() => echo.Open == 0, "every stream ends at the server too");

        await opening.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.PolicyViolation, TunnelProtocol.Revoked);
        await Eventually.Until(() => !relay.Registry.Open.Contains(opening), "the tunnel is let go");
        clock.IsLive(_wait).ShouldBeFalse();
    }

    private static readonly TimeSpan _wait = TimeSpan.FromMinutes(1);

    private Task<RelayHost> StartRelayAsync(TimeProvider? clock = null, TimeSpan? wait = null) =>
        RelayHost.StartAsync(
            _accounts, AgentCredential, redis.ConnectionString, _keys, new RecordingMetricsPublisher(),
            clock: clock,
            // Quick to notice a silent drop, as the server is.
            tunnel: new TunnelSettings
            {
                ResumeWait = wait ?? _wait,
                ResumableKeepAlive = TimeSpan.FromMilliseconds(300),
                ResumableKeepAliveTimeout = TimeSpan.FromMilliseconds(700)
            });

    private Task<TunnelledServer> StartServerAsync(
        CuttableLink link, TimeProvider? clock = null, IReadOnlyDictionary<string, int>? elsewhere = null) =>
        TunnelledServer.StartAsync(
            link.Hub, _credential, ServerName, clock: clock, elsewhere: elsewhere,
            tunnel: settings => settings with
            {
                KeepAlive = TimeSpan.FromMilliseconds(300),
                KeepAliveTimeout = TimeSpan.FromMilliseconds(700)
            });

    // Open at both ends. The relay registers a tunnel as it admits its server, and a connection that is
    // cut before the server has read that leaves it nothing to carry the tunnel on by: it opens a new
    // one, and has handled nothing of the one that was cut.
    private async Task<OpenTunnel> OpenedAsync(RelayHost relay, TunnelledServer server)
    {
        await Eventually.Until(
            () => relay.Registry.Find(_household, ServerName) is not null && server.IsAdmitted, "the tunnel opens");
        return relay.Registry.Find(_household, ServerName)!;
    }

    private async Task<McpClientManager> DialAsync(RelayHost relay) =>
        await McpClientManager.CreateAsync(
            "jonas", "fran", "test", [relay.OwnServers.Resolve(_household, ServerName)!], new McpClientHandlers(),
            callTokens: new CallTokens(_keys, TimeProvider.System));

    private static async Task<string> CallAsync(McpClientManager agent, string tool, string? call)
    {
        var function = agent.Tools.OfType<AIFunction>().Single(t => t.Name == $"mcp__{ServerName}__{tool}");
        var arguments = new AIFunctionArguments();
        if (call is not null)
        {
            arguments["call"] = call;
        }

        return (await function.InvokeAsync(arguments))!.ToString()!;
    }
}