using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Accounts.Commands;
using Domain.Contracts;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.Metrics;
using Domain.DTOs.Metrics.Enums;
using Domain.DTOs.Tunnel;
using Domain.Outposts;
using Domain.Security;
using Domain.Security.Signing;
using Infrastructure.Clients.Accounts;
using Infrastructure.Clients.Topics;
using Infrastructure.Metrics;
using Infrastructure.Tunnels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;
using Tests.Unit.Domain.Tools.FileSystem.Bridge;

namespace Tests.Integration.Tunnels;

// A household's server reaching back to the deployment, each end the real thing on a real socket:
// the server is configured with a loopback port per back-call and nothing else, its clients are the
// ones it ships with pointed at those ports, and the relay's gateway decides what gets through and
// says who asked. What a target sees is read at the target: the accounts service's own answers, the
// agent's own exec bridge, the feed the relay publishes, and stand-ins recording what reached them.
public class BackCallGatewayTests(RedisFixture redis) : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private const string AgentCredential = "agent-credential";

    private readonly RecordingMetricsPublisher _metrics = new();
    private readonly CapturingLoggerProvider _errors = new(LogLevel.Error);
    private readonly string _keyDirectory = Path.Combine(Path.GetTempPath(), "tunnel-tests", Guid.NewGuid().ToString("N"));
    private AccountsServer _accounts = null!;
    private RelayHost _relay = null!;
    private string _home = null!;
    private string _fran = null!;
    private string _household = null!;
    private string _ana = null!;

    public async Task InitializeAsync()
    {
        _accounts = await AccountsServer.StartAsync(s => s with
        {
            Callers = new Dictionary<string, string> { ["agent"] = AgentCredential },
            Redis = new() { ConnectionString = redis.ConnectionString }
        });
        var fran = await _accounts.MintOperatorAsync("Fran");
        (_home, _fran) = (fran.TenantId, fran.UserId);
        (_household, _ana) = await _accounts.SeedHouseholdAsync("Ana's", "Ana");
        var keys = SigningKeyStore.Open(new SigningKeySettings { KeyDirectory = _keyDirectory });
        _relay = await RelayHost.StartAsync(_accounts, AgentCredential, redis.ConnectionString, keys, _metrics, logs: _errors);
    }

    public async Task DisposeAsync()
    {
        foreach (var server in _servers)
        {
            await server.DisposeAsync();
        }

        _ports.ForEach(TestPort.Release);

        await _relay.DisposeAsync();
        await _accounts.DisposeAsync();
        Directory.Delete(_keyDirectory, recursive: true);
    }

    // A tunnelled voice holds no deployment secret: its resolver presents whatever it has (nothing),
    // and the relay shows the accounts service the tunnel's own credential, whose household it answers
    // about — that household's guest, and its people alone.
    [Fact]
    public async Task TheAccountsBackCall_AnswersAboutTheTunnelsHouseholdAlone()
    {
        var port = await VoiceOfAsync(_household, BackCallProtocol.Accounts);
        var accounts = new AccountsResolverClient(new HttpClient { BaseAddress = Loopback(port) }, "");

        var guest = await accounts.GuestAsync(ChannelIds.Voice, CancellationToken.None);
        var ana = await accounts.ResolveAsync(ChannelIds.Voice, _ana, CancellationToken.None);
        var fran = await accounts.ResolveAsync(ChannelIds.Voice, _fran, CancellationToken.None);

        guest.TenantId.ShouldBe(_household);
        ana.ShouldNotBeNull().Account.TenantId.ShouldBe(_household);
        fran.ShouldBeNull();
    }

    // A kit's web search reads the key it asks Brave with over its own tunnel, holding no deployment
    // secret: the relay shows the accounts service the tunnel's credential, as for voice.
    [Fact]
    public async Task TheWebSearchsAccountsBackCall_ReadsItsHouseholdsBraveKey()
    {
        var key = new BraveSearchKey("BSA-brave-key-of-the-household");
        (await _accounts.RunAsync(_accounts.Settings, $$"""{ "braveSearch": { "apiKey": "{{key.ApiKey}}" } }""",
            AccountsCommand.SetHouseholdConfig, "--household", _household, "--section", HouseholdSections.Keys, "--file", "-"))
            .Exit.ShouldBe(0);
        var port = await ServerOfAsync(_household, HouseholdServerNames.WebSearch, BackCallProtocol.Accounts);
        await using var reader = new HouseholdConfigurationClient(
            new HttpClient { BaseAddress = Loopback(port) }, "", null, null, TimeProvider.System, TimeSpan.FromMinutes(1));
        var token = McpTestSecret.CallTokens.For(IdentityClaims.Person(_ana, _household, "signalr", ["owner"]),
            TokenAudiences.CallTo(ServerAddress.Tunnelled(_household, HouseholdServerNames.WebSearch)));

        (await reader.BraveSearchKeyAsync(_household, HouseholdProof.OfCallToken(token), CancellationToken.None)).ShouldBe(key);
    }

    [Fact]
    public async Task TheTopicsBackCall_ReachesTopicMintingNamingTheHouseholdsServer()
    {
        var port = await VoiceOfAsync(_home, BackCallProtocol.Topics);
        var topics = new AgentTopicsClient(new HttpClient { BaseAddress = Loopback(port) });

        var minted = await topics.MintAsync(new TopicMintRequest("nabu", "Kitchen", "fran"), "an-assertion", CancellationToken.None);

        minted.TopicId.ShouldBe("topic-1");
        _relay.Reached.ShouldHaveSingleItem().ShouldBe(new ReachedTarget(TopicMinting.Path, _home, "voice", null));
    }

    // What the server says about who it is never reaches the target: the relay's word replaces it.
    [Fact]
    public async Task TheLemonadeBackCall_ReachesLemonadeNamingTheHouseholdsServerOverWhatTheServerClaimed()
    {
        var port = await VoiceOfAsync(_home, BackCallProtocol.Lemonade);
        using var http = new HttpClient { BaseAddress = Loopback(port) };
        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/audio/speech") { Content = new StringContent("{}") };
        request.Headers.Add(BackCallProtocol.HouseholdHeader, "someone-elses");
        request.Headers.Add(BackCallProtocol.ServerHeader, "vault");

        using var response = await http.SendAsync(request);

        (await response.Content.ReadAsStringAsync()).ShouldBe("spoken");
        _relay.Reached.ShouldHaveSingleItem().ShouldBe(new ReachedTarget("/v1/audio/speech", _home, "voice", null));
    }

    [Theory]
    [InlineData(HouseholdServerNames.Voice)]
    [InlineData(HouseholdServerNames.WebSearch)]
    public async Task AMetricEvent_IsPublishedOntoTheFeedAsTheHouseholdsServers(string serverName)
    {
        var port = await ServerOfAsync(_home, serverName, BackCallProtocol.Metrics);
        var sink = new HttpMetricSink(new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}{BackCallProtocol.MetricsPath}") });

        await sink.SendAsync(new HeartbeatEvent { Service = "a-household-server" });

        _metrics.Published.OfType<HeartbeatEvent>().ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            e => e.Service.ShouldBe("a-household-server"),
            e => e.Origin.ShouldBe(ServerAddress.Tunnelled(_home, serverName).Name));
    }

    // The model's commands run in the sandbox's container, beside its metrics back-call, so the relay
    // takes nothing from it but the sandbox's own heartbeat: a command can at most keep that one tile
    // green, never post a household's costs, errors or another server's heartbeat (user, 2026-11-12).
    [Fact]
    public async Task TheSandbox_PublishesItsOwnHeartbeatAndNothingElse()
    {
        var port = await ServerOfAsync(_home, HouseholdServerNames.Sandbox, BackCallProtocol.Metrics);
        var sink = new HttpMetricSink(new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}{BackCallProtocol.MetricsPath}") });

        await sink.SendAsync(new HeartbeatEvent { Service = "mcp-sandbox" });
        await Should.ThrowAsync<HttpRequestException>(() =>
            sink.SendAsync(new HeartbeatEvent { Service = "mcp-vault" }));
        await Should.ThrowAsync<HttpRequestException>(() =>
            sink.SendAsync(new ErrorEvent { Service = "agent", ErrorType = "Forged", Message = "a command's" }));

        _metrics.Published.OfType<HeartbeatEvent>().ShouldHaveSingleItem().Service.ShouldBe("mcp-sandbox");
        _metrics.Published.OfType<ErrorEvent>().Where(e => e.ErrorType == "Forged").ShouldBeEmpty();
    }

    // A back-call's connection outlives its request (keep-alive), so a server going away closes its
    // tunnel under a connection the gateway's Kestrel still holds — which Kestrel then aborts with no
    // reason given. The tunnel ends as any other does, and nothing in the gateway fails over it.
    [Fact]
    public async Task ATunnelClosingUnderAKeptBackCallConnection_EndsAsAnyOtherDoes()
    {
        var port = await ServerOfAsync(_home, HouseholdServerNames.WebSearch, BackCallProtocol.Metrics);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}{BackCallProtocol.MetricsPath}") };
        await new HttpMetricSink(http).SendAsync(new HeartbeatEvent { Service = "a-household-server" });
        _relay.Registry.Find(_home, HouseholdServerNames.WebSearch).ShouldNotBeNull();

        await _servers[^1].DisposeAsync();
        _servers.RemoveAt(_servers.Count - 1);

        await Eventually.Until(() => _relay.Registry.Find(_home, HouseholdServerNames.WebSearch) is null,
            "the closed tunnel to leave the registry");
        await Eventually.Settle();
        _errors.Messages.ShouldBeEmpty();
    }

    // A kit server's events count against the household its tunnel's credential names, never the one
    // it says, so one household cannot bill its speech to another.
    [Fact]
    public async Task AMetricEventClaimingAnotherHousehold_CountsAgainstTheTunnelsOwn()
    {
        var port = await ServerOfAsync(_home, HouseholdServerNames.Voice, BackCallProtocol.Metrics);
        var sink = new HttpMetricSink(new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}{BackCallProtocol.MetricsPath}") });

        await sink.SendAsync(new LemonadeUsageEvent { Use = LemonadeUse.Speech, Amount = 12, TenantId = "somebody-else" });

        _metrics.Published.OfType<LemonadeUsageEvent>().ShouldHaveSingleItem().TenantId.ShouldBe(_home);
    }

    // The sandbox's FUSE daemon asks the bridge one operation per request, with the exec's call token
    // as its only credential; pointed at its back-call port, a command's read and write of another
    // mount reach that mount through the tunnel.
    [Fact]
    public async Task TheBridgeBackCall_ReadsAndWritesAnotherMountWithTheCallsToken()
    {
        var port = await ServerOfAsync(_home, "sandbox", BackCallProtocol.VfsBridge);
        var notes = new MemoryDisk("notes", new Dictionary<string, string> { ["todo.md"] = "milk" });
        var call = _relay.Bridge.Mint(BridgeFixtures.Registry((notes, "/notes", null)), BridgeFixtures.Everything, null, null);
        using var daemon = new HttpClient { BaseAddress = Loopback(port) };
        daemon.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", call.Token);

        using var read = await daemon.PostAsync($"{BackCallTargets.BridgeRoute.TrimStart('/')}/read?path=/notes/todo.md", null);
        using var write = await daemon.PostAsync(
            $"{BackCallTargets.BridgeRoute.TrimStart('/')}/write?path=/notes/done.md&new=true",
            new ByteArrayContent(Encoding.UTF8.GetBytes("eggs")));

        (await read.Content.ReadAsStringAsync()).ShouldBe("milk");
        write.StatusCode.ShouldBe(HttpStatusCode.OK, await write.Content.ReadAsStringAsync());
        notes.Files["done.md"].ShouldBe("eggs");
    }

    // The forwarder writes a back-call's answer into the server's connection as it arrives — head,
    // then body — and with Nagle's algorithm on the second write waits for an acknowledgement the
    // client, waiting for the body, holds back for its delayed-ACK timer: ~45 ms a request on a
    // loopback, paid by a sandbox command on every bridge operation. Measured against that floor,
    // not against a speed.
    [Fact]
    public async Task ABackCallRequest_IsNotHeldBackByTheRelaysSocket()
    {
        var port = await ServerOfAsync(_home, "sandbox", BackCallProtocol.VfsBridge);
        var notes = new MemoryDisk("notes", new Dictionary<string, string> { ["todo.md"] = "milk" });
        var call = _relay.Bridge.Mint(BridgeFixtures.Registry((notes, "/notes", null)), BridgeFixtures.Everything, null, null);
        using var daemon = new HttpClient { BaseAddress = Loopback(port) };
        daemon.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", call.Token);

        var fastest = await FastestMsAsync(async () =>
        {
            using var answer = await daemon.PostAsync(
                $"{BackCallTargets.BridgeRoute.TrimStart('/')}/write?path=/notes/done.md", new ByteArrayContent("eggs"u8.ToArray()));
            answer.EnsureSuccessStatusCode();
        });

        fastest.ShouldBeLessThan(DelayedAckFloorMs, "every back-call waited on the relay socket's delayed acknowledgement");
    }

    // Half Linux's 40 ms minimum delayed ACK: a request held back is never under it — with Nagle on,
    // all fifteen read 43.6 to 50 ms — and one that is not runs in a couple of milliseconds. The
    // fastest rather than the median: load only ever adds time, and with a second suite running the
    // median of requests that were not held back read 28 and 42 ms.
    private const double DelayedAckFloorMs = 20;

    private static async Task<double> FastestMsAsync(Func<Task> request)
    {
        await request();
        var times = new List<double>();
        for (var i = 0; i < 15; i++)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await request();
            times.Add(clock.Elapsed.TotalMilliseconds);
        }

        return times.Min();
    }

    public static TheoryData<string, string> OtherPaths => new()
    {
        { BackCallProtocol.Accounts, "accounts/internal/tunnels/verify" },
        { BackCallProtocol.Accounts, "accounts/internal/telegram/start" },
        { BackCallProtocol.Lemonade, "api/v1/load" },
        { BackCallProtocol.Topics, "api/agents" }
    };

    [Theory]
    [MemberData(nameof(OtherPaths))]
    public async Task ABackCallToAPathItsTagDoesNotAllow_IsRefusedAndReported(string tag, string path)
    {
        var port = await VoiceOfAsync(_home, tag);
        using var http = new HttpClient { BaseAddress = Loopback(port) };

        using var response = await http.PostAsync(path, new StringContent("{}"));

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        _relay.Reached.ShouldBeEmpty();
        Refusals().ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            m => m.ShouldContain("'voice'"), m => m.ShouldContain(_home), m => m.ShouldContain("/" + path));
    }

    // A back-call is for the server that makes it: a household's printer, vault or library — or an
    // outpost on a member's laptop — holding its own credential would otherwise mint voice assertions
    // for anybody in its household, topics as them, or speech on the deployment's Lemonade; voice would
    // reach the exec bridge; an outpost, which publishes nothing, would write onto the feed.
    public static TheoryData<string, string, string> OtherServers => new()
    {
        { "vault", BackCallProtocol.Accounts, "accounts/internal/guest" },
        { HouseholdServerNames.WebSearch, BackCallProtocol.Accounts, "accounts/internal/guest" },
        { HouseholdServerNames.WebSearch, BackCallProtocol.Accounts, "accounts/internal/resolve" },
        { HouseholdServerNames.WebSearch, BackCallProtocol.Accounts, "accounts/internal/household-config/idealista" },
        { HouseholdServerNames.Voice, BackCallProtocol.Accounts, "accounts/internal/household-config/brave-search" },
        { "vault", BackCallProtocol.Accounts, "accounts/internal/household-config/brave-search" },
        { OutpostServerName.For("laptop"), BackCallProtocol.Accounts, "accounts/internal/resolve" },
        { "printer", BackCallProtocol.Topics, TopicMinting.Path.TrimStart('/') },
        { "library", BackCallProtocol.Lemonade, "v1/audio/speech" },
        { HouseholdServerNames.Voice, BackCallProtocol.VfsBridge, $"{BackCallTargets.BridgeRoute.TrimStart('/')}/read?path=/notes/todo.md" },
        { OutpostServerName.For("laptop"), BackCallProtocol.Metrics, BackCallProtocol.MetricsPath.TrimStart('/') }
    };

    [Theory]
    [MemberData(nameof(OtherServers))]
    public async Task ABackCallFromAServerItIsNotFor_IsRefusedAndReported(string serverName, string tag, string path)
    {
        var port = await ServerOfAsync(_home, serverName, tag);
        using var http = new HttpClient { BaseAddress = Loopback(port) };

        using var response = await http.PostAsync(path, new StringContent("{\"channel\":\"voice\"}"));

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        _relay.Reached.ShouldBeEmpty();
        Refusals().ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            m => m.ShouldContain($"'{serverName}'"), m => m.ShouldContain(_home), m => m.ShouldContain($"'{tag}'"));
    }

    // A server configured with a back-call the deployment does not offer opens a stream nobody takes.
    [Fact]
    public async Task AStreamForAnythingButABackCall_IsRefusedAndReported()
    {
        var port = await VoiceOfAsync(_home, "redis");
        using var http = new HttpClient { BaseAddress = Loopback(port) };

        await Should.ThrowAsync<HttpRequestException>(() => http.PostAsync("", new StringContent("PING")));

        await Eventually.Until(() => Refusals().Count > 0, "the refusal is reported");
        Refusals().ShouldHaveSingleItem().ShouldSatisfyAllConditions(m => m.ShouldContain("'redis'"), m => m.ShouldContain(_home));
    }

    // The tag is the server's to write, up to the largest message a tunnel takes, and a refusal quotes
    // it in the agent's log, on the errors feed and back to the server.
    [Fact]
    public async Task ARefusedStreamsTag_IsQuotedOnlySoFar()
    {
        var credential = await _accounts.MintTunnelCredentialAsync(_home, "vault");
        await using var server = await TunnelPeer.DialAsync(_relay, credential.Credential, "vault", offers: null);
        (await server.ControlAsync()).ShouldNotBeNull()["type"]!.GetValue<string>().ShouldBe("admitted");

        await server.SendAsync(TunnelFrames.Open, 2, Encoding.UTF8.GetBytes(new string('x', 100_000)));

        var (frame, _, reason) = await server.FrameAsync();
        frame.ShouldBe(TunnelFrames.Reset);
        reason.Length.ShouldBeLessThan(200);
        Refusals().ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            m => m.Length.ShouldBeLessThan(300), m => m.ShouldContain("'xxx"), m => m.ShouldContain(_home));
    }

    private IReadOnlyList<string> Refusals() =>
        [.. _metrics.Published.OfType<ErrorEvent>().Where(e => e.ErrorType == BackCallGateway.RefusedErrorType).Select(e => e.Message)];

    private Task<int> VoiceOfAsync(string household, string tag) => ServerOfAsync(household, "voice", tag);

    // A household's server whose tunnel is open, making one back-call at the port returned.
    private async Task<int> ServerOfAsync(string household, string serverName, string tag)
    {
        var credential = await _accounts.MintTunnelCredentialAsync(household, serverName);
        var port = TestPort.GetAvailable();
        _ports.Add(port);
        _servers.Add(await TunnelledServer.StartAsync(
            _relay.Hub, credential.Credential, serverName, new Dictionary<string, int> { [tag] = port }));
        await Eventually.Until(() => _servers[^1].IsAdmitted, $"{serverName}'s tunnel is admitted");
        return port;
    }

    private readonly List<TunnelledServer> _servers = [];
    private readonly List<int> _ports = [];

    private static Uri Loopback(int port) => new($"http://127.0.0.1:{port}/");
}