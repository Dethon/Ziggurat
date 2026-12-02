using System.Collections.Concurrent;
using System.ComponentModel;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.DTOs.Household;
using Domain.DTOs.Tunnel;
using Domain.Extensions;
using Domain.Outposts;
using Domain.Security;
using Domain.Security.Signing;
using Domain.Tools.FileSystem.Bridge;
using Infrastructure.Agents;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Agents.Mcp;
using Infrastructure.Tunnels;
using Mcp.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Moq;
using Shouldly;
using Tests.Integration.Agents;
using Tests.Integration.Fixtures;
using Tests.Integration.McpServers;
using Tests.Unit;
using Tests.Unit.Domain.Tools.FileSystem.Bridge;

namespace Tests.Integration.Tunnels;

// What the agent makes of a server whose tunnel is paused. What is already going through it waits, and
// so does a call a running turn makes, unsent. What would start something does not: a person is waiting
// on it, and nobody knows whether the server will be back. Whichever it was, the server is there again
// once its tunnel is carried on, though nothing about it but that has changed.
//
// Two classes over one harness, since each case is a relay and an accounts server of its own: as one class of
// fifty-three cases it was a forty-second chain that ended the run.
public abstract class TunnelPausedHarness(RedisFixture redis) : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private protected const string AgentCredential = "agent-credential";
    private protected const string PageTag = "chat";
    private protected const string EchoTag = "echo";

    // Well short of a pause, and of the 10 s a dial is given.
    private protected static readonly TimeSpan _promptly = TimeSpan.FromSeconds(8);

    private protected readonly string _keyDirectory = Path.Combine(Path.GetTempPath(), "tunnel-tests", Guid.NewGuid().ToString("N"));
    private protected readonly RecordingMetricsPublisher _metrics = new();
    private protected readonly List<(IReadOnlyList<ChatMessage> Messages, IList<AITool> Tools)> _turns = [];
    private protected readonly Held _held = new();
    private protected Kind _kind;
    private protected string? _modelCalls;
    private protected Func<Task>? _beforeItAnswers;
    private protected AccountsServer _accounts = null!;
    private protected RelayHost _relay = null!;
    private protected CuttableLink _link = null!;
    private protected SigningKeyStore _keys = null!;
    private protected string _household = null!;

    public enum Kind
    {
        Household,
        Outpost
    }

    public async Task InitializeAsync()
    {
        _accounts = await AccountsServer.StartAsync(s => s with
        {
            Callers = new Dictionary<string, string> { ["agent"] = AgentCredential },
            Redis = new() { ConnectionString = redis.ConnectionString }
        });
        _household = (await _accounts.MintOperatorAsync("Fran")).TenantId;
        _keys = SigningKeyStore.Open(new SigningKeySettings { KeyDirectory = _keyDirectory });
        _relay = await RelayHost.StartAsync(_accounts, AgentCredential, redis.ConnectionString, _keys, _metrics);
        _link = new CuttableLink(_relay.Port);
    }

    public async Task DisposeAsync()
    {
        _held.Release();
        await _link.DisposeAsync();
        await _relay.DisposeAsync();
        await _accounts.DisposeAsync();
        Directory.Delete(_keyDirectory, recursive: true);
    }

    public enum Caller
    {
        Tool,
        Mount
    }

    // ---- what the tests share

    private protected static string NameOf(Kind kind) => kind == Kind.Household ? "vault" : OutpostServerName.For("laptop");

    private protected async Task<TunnelledServer> StartAsync(
        Kind kind, IReadOnlyDictionary<string, int>? elsewhere = null,
        IReadOnlyDictionary<string, int>? listeners = null, Action<WebApplication>? routes = null)
    {
        _kind = kind;
        var name = NameOf(kind);
        var credential = (await _accounts.MintTunnelCredentialAsync(_household, name)).Credential;
        var server = await TunnelledServer.StartAsync(
            _link.Hub, credential, name, elsewhere: elsewhere, listeners: listeners, routes: routes,
            mcp: mcp => mcp
                .WithTools<HeldMountTools>()
                .WithPrompts<ServedPrompts>()
                .WithResources<ServedResources>()
                .WithMessageFilters(filters => filters.AddIncomingFilter(next => async (context, ct) =>
                {
                    if (context.JsonRpcMessage is JsonRpcRequest { Method: var method })
                    {
                        await _held.OnAsync(method, ct);
                    }

                    await next(context, ct);
                })));
        await Eventually.Until(
            () => _relay.Registry.Find(_household, name) is not null && server.IsAdmitted, "the tunnel opens");
        return server;
    }

    private protected async Task<OpenTunnel> OpenAsync(Kind kind)
    {
        await Eventually.Until(() => _relay.Registry.Find(_household, NameOf(kind)) is not null, "the tunnel opens");
        return _relay.Registry.Find(_household, NameOf(kind))!;
    }

    private protected async Task PauseAsync(OpenTunnel opening)
    {
        _link.Down = true;
        _link.Cut();
        await Eventually.Until(() => opening.IsPaused, "the relay notices");
    }

    private protected async Task CarryOnAsync(OpenTunnel opening)
    {
        _link.Down = false;
        await Eventually.Until(() => !opening.IsPaused, "the tunnel is carried on");
        opening.IsOpen.ShouldBeTrue();
    }

    private protected TunnelListing Listing() => new(_relay.Registry, NullLogger<TunnelListing>.Instance);

    private protected async Task<McpClientManager> DialAsync() =>
        await McpClientManager.CreateAsync(
            "jonas", "fran", "test", [_relay.OwnServers.Resolve(_household, "vault")!], new McpClientHandlers(),
            callTokens: new CallTokens(_keys, TimeProvider.System));

    // What either says, as text: an answer, or why there is none.
    private protected static async Task<string> CallAsync(McpClientManager agent, Caller caller, string? call, CancellationToken ct)
    {
        if (caller == Caller.Mount)
        {
            var server = agent.DialledServers.Single();
            var mount = new McpFileSystemBackend(server.Client, "vault", advertisedOperations: null, link: server.Link);
            return await mount.RemoveAsTextAsync(call!, ct);
        }

        var tool = agent.Tools.OfType<AIFunction>().Single(t => t.Name == (call is null ? "mcp__vault__who" : "mcp__vault__held"));
        var arguments = new AIFunctionArguments();
        if (call is not null)
        {
            arguments["call"] = call;
        }

        return (await tool.InvokeAsync(arguments, ct))!.ToString()!;
    }

    private protected McpAgent Agent()
    {
        var model = new Mock<IChatClient>();
        model
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken>((messages, options, _) =>
            {
                _turns.Add(([.. messages], options?.Tools ?? []));
                return AnswerAsync();
            });
        return new McpAgent(
            TestAgentSpec.Default with
            {
                TenantId = _household,
                UsesOutposts = true,
                McpServerEndpoints = [McpServerEndpoint.OwnServer("vault")]
            },
            new FunctionInvokingChatClient(model.Object),
            Mock.Of<IThreadStateStore>(),
            _metrics,
            TimeProvider.System,
            [],
            [],
            outposts: _relay.Outposts,
            callTokens: new CallTokens(_keys, TimeProvider.System),
            ownServers: _relay.OwnServers);
    }

    // "ok", or once asked to, first a call to the held tool.
    private protected async IAsyncEnumerable<ChatResponseUpdate> AnswerAsync()
    {
        if (_beforeItAnswers is { } before)
        {
            _beforeItAnswers = null;
            await before();
        }

        AIContent says = _modelCalls is { } call
            ? new FunctionCallContent("call-1", "mcp__vault__held", new Dictionary<string, object?> { ["call"] = call })
            : new TextContent("ok");
        _modelCalls = null;
        yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [says] };
    }

    private protected ViewerRegistries Registries()
    {
        var households = new ViewerRegistriesTests.FakeHouseholds();
        households.Add(
            _household,
            new AgentsSection
            {
                Agents =
                [
                    new HouseholdAgent
                    {
                        Id = "jonas",
                        Definition = new AgentDefinition
                        {
                            Id = "jonas", Name = "Jonas", Model = "m",
                            McpServerEndpoints = ["vault"], EnabledFeatures = ["filesystem"]
                        }
                    }
                ]
            },
            ownServers: ["vault"]);
        return new ViewerRegistries(
            new AgentDefinitionProvider(new HouseholdAgentSource(households, new SharedServers()), new CustomAgentRegistry()),
            McpTestSecret.Credentials, TimeProvider.System, _relay.OwnServers, new CallTokens(_keys, TimeProvider.System));
    }

    private protected static Task TurnAsync(
        McpAgent agent, Microsoft.Agents.AI.AgentSession session, CancellationToken ct = default) =>
        agent.RunStreamingAsync([new ChatMessage(ChatRole.User, "hello")], session, cancellationToken: ct)
            .ToListAsync(ct).AsTask();

    private protected bool IsOffered(int turn, Kind kind) =>
        _turns[turn].Tools.Any(t => t.Name.StartsWith($"mcp__{NameOf(kind)}__", StringComparison.Ordinal));

    // Of the server the turn is about. A turn with an outpost has no vault either, and says so.
    private protected IReadOnlyList<string> OfflineIn(int turn) =>
        _kind == Kind.Outpost
            ? []
            : _turns[turn].Messages.Last(m => m.Role == ChatRole.User).GetOfflineServers() ?? [];

    private protected static async Task ReadAsync(Mcp.Hosting.Tunnel.TunnelStream stream, string expected)
    {
        var read = new byte[expected.Length];
        await stream.ReadExactlyAsync(read).AsTask().WaitAsync(TimeSpan.FromSeconds(15));
        System.Text.Encoding.UTF8.GetString(read).ShouldBe(expected);
    }

    private protected sealed record GatedSettings : IMcpHostSettings
    {
        public McpGateSettings Mcp => McpTestSecret.Gate;
    }

    // Dropped, with nobody who waits for that told yet.
    private protected sealed class UnnoticedDrop : ITunnelOpening
    {
        public bool IsConnected { get; set; } = true;

        public long Resumes => 0;

        public Task<bool> ConnectedAsync(CancellationToken ct) => Task.FromResult(true);

        public Task DroppedAsync(CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);
    }

    // Goes to the server, until that method is asked of it: then the tunnel has gone.
    private protected sealed class DropsAt(string method, UnnoticedDrop opening, Uri server) : DelegatingHandler(new SocketsHttpHandler())
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is { } content && (await content.ReadAsStringAsync(ct)).Contains(method))
            {
                opening.IsConnected = false;
                throw new HttpRequestException("the stream was reset");
            }

            request.RequestUri = server;
            request.Headers.Add("Authorization", SharedSecret.Header(McpTestSecret.Value));
            return await base.SendAsync(request, ct);
        }
    }

    // What the server was asked, and the one method it does not answer until it is let.
    private protected sealed class Held
    {
        private readonly ConcurrentQueue<string> _asked = new();
        private TaskCompletionSource _released = Create();
        private string? _method;

        public bool Failing { get; set; }

        public bool Reached { get; private set; }

        public int Total => _asked.Count;

        public int Count(string method) => _asked.Count(m => m == method);

        public void Hold(string method) => (_method, Reached, _released) = (method, false, Create());

        public void Release()
        {
            _method = null;
            _released.TrySetResult();
        }

        public async Task OnAsync(string method, CancellationToken ct)
        {
            _asked.Enqueue(method);
            if (Failing)
            {
                throw new McpProtocolException("not now", McpErrorCode.InternalError);
            }

            if (method == _method)
            {
                Reached = true;
                await _released.Task.WaitAsync(ct);
            }
        }

        private static TaskCompletionSource Create() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [McpServerToolType]
    private protected sealed class HeldMountTools
    {
        // The mount's way to the same held call.
        [McpServerTool(Name = "fs_delete")]
        [Description("Runs until it is let finish.")]
        public static async Task<string> Delete(string path, CancellationToken ct) =>
            FsResultContract.ToNode(new FsRemoveResult
            {
                Status = "trashed",
                Message = await HeldTools.Held(path, ct),
                OriginalPath = path,
                TrashPath = path
            }).ToJsonString();
    }

    [McpServerPromptType]
    private protected sealed class ServedPrompts
    {
        [McpServerPrompt(Name = "served_prompt")]
        [Description("How this server works.")]
        public static string Served() => "Works as it does.";
    }

    // A mount as an older server publishes one, so a build has a resource to list and to read.
    [McpServerResourceType]
    private protected sealed class ServedResources
    {
        [McpServerResource(UriTemplate = "filesystem://served", Name = "served", MimeType = "application/json")]
        [Description("A mount.")]
        public static string Served() => """{"name":"served","mountPoint":"outpost:laptop","operations":["fs_delete"]}""";
    }
}

public class TunnelPausedTests(RedisFixture redis) : TunnelPausedHarness(redis)
{
    [Theory]
    [InlineData(Kind.Household)]
    [InlineData(Kind.Outpost)]
    public async Task APausedTunnel_IsNotThereToStartAnythingOn_AndIsForWhatItCarries(Kind kind)
    {
        await using var echo = new EchoListener();
        await using var server = await StartAsync(kind, elsewhere: new Dictionary<string, int> { [EchoTag] = echo.Port });
        var opening = await OpenAsync(kind);
        await using var already = await opening.OpenStreamAsync(EchoTag, CancellationToken.None);
        using var watching = new CancellationTokenSource();
        var changes = new ConcurrentQueue<TunnelChange>();
        var watch = Task.Run(async () =>
        {
            await foreach (var change in _relay.Registry.WatchAsync(watching.Token))
            {
                changes.Enqueue(change);
            }
        });
        await Eventually.Until(() => changes.Count == 1, "the watcher is told of the tunnel there is");
        using var requests = new HttpClient(_relay.Registry.StreamsTo(_household, NameOf(kind), EchoTag));

        await PauseAsync(opening);

        _relay.Registry.Find(_household, NameOf(kind)).ShouldBeNull();
        _relay.Registry.FindHome(NameOf(kind)).ShouldBeNull();
        _relay.OwnServers.Resolve(_household, NameOf(kind)).ShouldBeNull();
        _relay.Outposts.Live(_household).ShouldBeEmpty();
        (await Listing().ListAsync(_household, CancellationToken.None)).ShouldBeEmpty();
        (await Should.ThrowAsync<HttpRequestException>(
            requests.GetStringAsync("http://server.tunnel/").WaitAsync(_promptly))).Message.ShouldContain("offline");

        _relay.Registry.Open.ShouldBe([opening]);
        opening.IsOpen.ShouldBeTrue();
        opening.Closed.IsCancellationRequested.ShouldBeFalse();
        await already.WriteAsync("already"u8.ToArray());
        await using var since = await opening.OpenStreamAsync(EchoTag, CancellationToken.None);
        await since.WriteAsync("since"u8.ToArray());

        await CarryOnAsync(opening);

        await ReadAsync(already, "already");
        await ReadAsync(since, "since");
        _relay.Registry.Find(_household, NameOf(kind)).ShouldBeSameAs(opening);
        (await Listing().ListAsync(_household, CancellationToken.None)).ShouldHaveSingleItem();
        changes.Count.ShouldBe(1, "neither the pause nor its end is a change of which tunnels there are");
        await watching.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(watch);
    }

    // The relay registers a tunnel before anything goes over its connection. Were it not there yet, a
    // server that opens a new tunnel over its old one would be offline to a turn that asked in between.
    [Fact]
    public async Task ATunnelWhoseConnectionHasNotBegun_IsNoPausedOne()
    {
        await using var mux = new Mcp.Hosting.Tunnel.TunnelMux(
            Mcp.Hosting.Tunnel.TunnelEnd.Relay, new ResumeGrant("id", TimeSpan.FromSeconds(60)), (_, _) => Task.CompletedTask);

        mux.IsConnected.ShouldBeTrue();
        (await mux.ConnectedAsync(CancellationToken.None).WaitAsync(_promptly)).ShouldBeTrue();
    }

    // A reply that is still coming is the same connection's before and after, and so is the next request:
    // the pool of a tunnel that was carried on is still that tunnel's.
    [Fact]
    public async Task AStreamedAnswer_GoesOn_AndTheNextRequestIsOnTheSameConnections()
    {
        using var port = TestPort.Lease();
        var rest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await StartAsync(
            Kind.Household,
            listeners: new Dictionary<string, int> { [PageTag] = port },
            routes: app =>
            {
                app.MapGet("/connection", (HttpContext http) => http.Connection.Id);
                app.MapGet("/stream", async (HttpContext http) =>
                {
                    await http.Response.WriteAsync("first\n");
                    await http.Response.Body.FlushAsync();
                    await rest.Task.WaitAsync(http.RequestAborted);
                    await http.Response.WriteAsync("last");
                });
            });
        var opening = await OpenAsync(Kind.Household);
        using var client = new HttpClient(_relay.Registry.StreamsTo(_household, NameOf(Kind.Household), PageTag))
        {
            BaseAddress = new Uri("http://server.tunnel")
        };
        var connection = await client.GetStringAsync("/connection");
        using var response = await client.GetAsync("/stream", HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        (await reader.ReadLineAsync()).ShouldBe("first");

        await PauseAsync(opening);
        // Refused, and no reason to let go of the connections that others are still on.
        (await Should.ThrowAsync<HttpRequestException>(client.GetStringAsync("/connection").WaitAsync(_promptly)))
            .Message.ShouldContain("offline");
        await CarryOnAsync(opening);
        rest.SetResult();

        (await reader.ReadToEndAsync().WaitAsync(_promptly)).ShouldBe("last");
        (await client.GetStringAsync("/connection")).ShouldBe(connection);
    }

    [Theory]
    [InlineData(Caller.Tool)]
    [InlineData(Caller.Mount)]
    public async Task ACallMadeWhileItsServersTunnelIsPaused_WaitsUnsent_AndIsThenMadeOnce(Caller caller)
    {
        await using var server = await StartAsync(Kind.Household);
        var opening = await OpenAsync(Kind.Household);
        await using var agent = await DialAsync();
        await PauseAsync(opening);
        var call = Guid.NewGuid().ToString("N");
        var outstanding = opening.Outstanding;

        var answer = CallAsync(agent, caller, call, CancellationToken.None);
        await Eventually.Settle();
        answer.IsCompleted.ShouldBeFalse();
        // Not the streams: a call goes out on one that its client already has open.
        opening.Outstanding.ShouldBe(outstanding, "nothing of it waits in the tunnel");
        await CarryOnAsync(opening);

        await Eventually.Until(() => HeldTools.Runs(call) == 1, "the call is made");
        HeldTools.Release(call);
        (await answer.WaitAsync(_promptly)).ShouldContain(call);
        await Eventually.Settle();
        HeldTools.Runs(call).ShouldBe(1);
    }

    [Theory]
    [InlineData(Caller.Tool)]
    [InlineData(Caller.Mount)]
    public async Task ACallWaitingForATunnelThatThenCloses_WasNotSent(Caller caller)
    {
        await using var server = await StartAsync(Kind.Household);
        var opening = await OpenAsync(Kind.Household);
        await using var agent = await DialAsync();
        await PauseAsync(opening);
        var call = Guid.NewGuid().ToString("N");
        var answer = CallAsync(agent, caller, call, CancellationToken.None);
        await Eventually.Settle();
        answer.IsCompleted.ShouldBeFalse();

        await opening.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.PolicyViolation, TunnelProtocol.Revoked);

        var said = await answer.WaitAsync(_promptly);
        said.ShouldContain("not sent");
        said.ShouldContain("nothing was done");
        said.ShouldNotContain("unknown");
        _link.Down = false;
        await Eventually.Until(
            () => _relay.Registry.Find(_household, NameOf(Kind.Household)) is { } now && now != opening, "the server is back");
        await Eventually.Settle();
        HeldTools.Runs(call).ShouldBe(0);
    }

    // As a voice turn's person stops it: the turn's own token. The call was never begun, so there is
    // nothing of it to arrive once the server is back.
    [Theory]
    [InlineData(Caller.Tool)]
    [InlineData(Caller.Mount)]
    public async Task ACallStoppedWhileItWaits_IsNeverMade(Caller caller)
    {
        await using var server = await StartAsync(Kind.Household);
        var opening = await OpenAsync(Kind.Household);
        await using var agent = await DialAsync();
        await PauseAsync(opening);
        var call = Guid.NewGuid().ToString("N");
        using var turn = new CancellationTokenSource();
        var outstanding = opening.Outstanding;
        var answer = CallAsync(agent, caller, call, turn.Token);
        await Eventually.Settle();

        await turn.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(answer.WaitAsync(_promptly));
        opening.Outstanding.ShouldBe(outstanding, "there is nothing of it to arrive");
        await CarryOnAsync(opening);
        (await CallAsync(agent, Caller.Tool, null, CancellationToken.None).WaitAsync(_promptly)).ShouldContain("account");
        HeldTools.Runs(call).ShouldBe(0);
    }

    // Once it has been sent nobody can say how far it got, however soon the connection then dropped.
    [Theory]
    [InlineData(Caller.Tool)]
    [InlineData(Caller.Mount)]
    public async Task ACallOnItsWayWhenTheTunnelDropsAndThenCloses_HasAnUnknownOutcome(Caller caller)
    {
        await using var server = await StartAsync(Kind.Household);
        var opening = await OpenAsync(Kind.Household);
        await using var agent = await DialAsync();
        var call = Guid.NewGuid().ToString("N");
        var answer = CallAsync(agent, caller, call, CancellationToken.None);
        await Eventually.Until(() => HeldTools.Runs(call) == 1, "the call reaches the server");
        await PauseAsync(opening);

        await opening.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.PolicyViolation, TunnelProtocol.Revoked);

        (await answer.WaitAsync(_promptly)).ShouldContain("unknown");
        HeldTools.Release(call);
    }

    [Theory]
    [InlineData(Kind.Household)]
    [InlineData(Kind.Outpost)]
    public async Task ATurnThatStartsDuringAPause_GoesWithoutTheServer_AndALaterOneHasItBack(Kind kind)
    {
        await using var server = await StartAsync(kind);
        var opening = await OpenAsync(kind);
        await using var agent = Agent();
        var conversation = await agent.CreateSessionAsync();
        await PauseAsync(opening);

        await TurnAsync(agent, conversation);
        await CarryOnAsync(opening);
        await TurnAsync(agent, conversation);

        IsOffered(0, kind).ShouldBeFalse();
        OfflineIn(0).ShouldBe(kind == Kind.Household ? ["vault"] : []);
        IsOffered(1, kind).ShouldBeTrue();
        OfflineIn(1).ShouldBeEmpty();
        _relay.Registry.Find(_household, NameOf(kind)).ShouldBeSameAs(opening);
    }

    // The same, for a conversation that had the server: what it held is let go without a word to a
    // server that cannot hear it.
    [Theory]
    [InlineData(Kind.Household)]
    [InlineData(Kind.Outpost)]
    public async Task ATurnThatStartsDuringAPause_ReplacesASessionThatHadTheServer_WaitingForNothing(Kind kind)
    {
        await using var server = await StartAsync(kind);
        var opening = await OpenAsync(kind);
        await using var agent = Agent();
        var conversation = await agent.CreateSessionAsync();
        await TurnAsync(agent, conversation);
        await PauseAsync(opening);

        await TurnAsync(agent, conversation).WaitAsync(_promptly);
        await CarryOnAsync(opening);
        await TurnAsync(agent, conversation).WaitAsync(_promptly);

        IsOffered(0, kind).ShouldBeTrue();
        IsOffered(1, kind).ShouldBeFalse();
        OfflineIn(1).ShouldBe(kind == Kind.Household ? ["vault"] : []);
        IsOffered(2, kind).ShouldBeTrue();
    }

    // A whole turn whose server's tunnel drops before its model calls one of its tools. A person who
    // stops it (the turn's token, which is what a voice satellite's stop cancels) is not kept waiting
    // for the server, and one who does not gets the rest of the turn.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunningTurnsCallToAPausedServer_CanBeStopped_AndOtherwiseGoesOn(bool stopped)
    {
        await using var server = await StartAsync(Kind.Household);
        var opening = await OpenAsync(Kind.Household);
        await using var agent = Agent();
        var conversation = await agent.CreateSessionAsync();
        var call = Guid.NewGuid().ToString("N");
        _modelCalls = call;
        _beforeItAnswers = () => PauseAsync(opening);
        using var stop = new CancellationTokenSource();

        var turn = TurnAsync(agent, conversation, stop.Token);
        await Eventually.Until(() => opening.IsPaused && _modelCalls is null, "the model calls the tool");
        await Eventually.Settle();
        turn.IsCompleted.ShouldBeFalse();
        if (stopped)
        {
            await stop.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(turn.WaitAsync(_promptly));
        }

        await CarryOnAsync(opening);
        if (!stopped)
        {
            await Eventually.Until(() => HeldTools.Runs(call) == 1, "the call is made");
            HeldTools.Release(call);
            await turn.WaitAsync(_promptly);
            _turns[^1].Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>()
                .ShouldContain(result => result.Result!.ToString()!.Contains(call));
        }

        await Eventually.Settle();
        HeldTools.Runs(call).ShouldBe(stopped ? 0 : 1);
    }

    // What a sandbox's command asks of a mount comes through the agent, and goes the same way. The
    // daemon gives an operation 120 s, and its request's end ends the wait.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASandboxCommandsCallToAPausedMount_Waits_AndIsMadeOnceUnlessItIsGivenUp(bool givenUp)
    {
        await using var server = await StartAsync(Kind.Household);
        var opening = await OpenAsync(Kind.Household);
        await using var agent = await DialAsync();
        var dialled = agent.DialledServers.Single();
        var registry = new VirtualFileSystemRegistry();
        registry.Mount(
            new FileSystemMount("vault", "/vault", "The vault."),
            new McpFileSystemBackend(dialled.Client, "vault", advertisedOperations: null, link: dialled.Link));
        var bridge = new VfsBridge(TimeProvider.System, new VfsBridgeSettings())
            .Mint(registry, BridgeFixtures.Everything, null, null);
        await PauseAsync(opening);
        var call = Guid.NewGuid().ToString("N");
        using var request = new CancellationTokenSource();
        var outstanding = opening.Outstanding;

        var answer = bridge.DeleteAsync($"/vault/{call}", request.Token);
        await Eventually.Settle();
        answer.IsCompleted.ShouldBeFalse();
        opening.Outstanding.ShouldBe(outstanding);
        if (givenUp)
        {
            await request.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(answer.WaitAsync(_promptly));
        }

        await CarryOnAsync(opening);
        if (!givenUp)
        {
            await Eventually.Until(() => HeldTools.Runs(call) == 1, "the call is made");
            HeldTools.Release(call);
            (await answer.WaitAsync(_promptly)).ShouldBeOfType<BridgeAnswer<bool>.Ok>();
        }

        await Eventually.Settle();
        HeldTools.Runs(call).ShouldBe(givenUp ? 0 : 1);
    }

    // What a built app reads through: kept for a while and asked whether it is stale, rather than
    // compared at a turn's start.
    [Theory]
    [InlineData(null)]
    [InlineData(RequestMethods.ServerDiscover)]
    [InlineData(RequestMethods.ToolsList)]
    [InlineData(RequestMethods.ResourcesList)]
    public async Task ARegistryBuiltWithoutAPausedServer_IsStaleOnceItIsBack(string? step)
    {
        await using var server = await StartAsync(Kind.Household);
        var opening = await OpenAsync(Kind.Household);
        var registries = Registries();
        var viewer = IdentityClaims.Person("fran", _household, AppChannels.Apps, ["member"]);
        Task<ViewerRegistry> build() => registries.BuildAsync(viewer, "jonas", CancellationToken.None);
        if (step is null)
        {
            await PauseAsync(opening);
        }
        else
        {
            _held.Hold(step);
        }

        var building = build();
        if (step is not null)
        {
            await Eventually.Until(() => _held.Reached, $"the build asks for {step}");
            await PauseAsync(opening);
        }

        await using var without = await building.WaitAsync(_promptly);
        without.Offline.ShouldBe(["vault"]);
        without.Registry.GetMounts().ShouldBeEmpty();
        (await without.IsStaleAsync(CancellationToken.None)).ShouldBeFalse();

        _held.Release();
        await CarryOnAsync(opening);
        (await without.IsStaleAsync(CancellationToken.None)).ShouldBeTrue();
        await using var back = await build().WaitAsync(_promptly);
        back.Offline.ShouldBeEmpty();
        back.Registry.GetMounts().ShouldHaveSingleItem();

        await PauseAsync(opening);
        await CarryOnAsync(opening);
        (await back.IsStaleAsync(CancellationToken.None)).ShouldBeFalse();
    }

    // The same where the failure is all that is known so far: a mount that could not be read is only
    // left out, so it is the tunnel, asked once everything has answered, that says the server went.
    [Fact]
    public async Task AFailureThatIsSwallowed_AsTheTunnelGoes_LeavesTheServerOutWhole()
    {
        await using var server = await InMemoryMcpServer.StartAsync(services => services
            .AddToolServer(new GatedSettings())
            .WithTools<HeldMountTools>()
            .WithResources<ServedResources>());
        var opening = new UnnoticedDrop();
        using var through = new HttpClient(new DropsAt(RequestMethods.ResourcesRead, opening, new Uri(server.Endpoint)));
        var endpoint = McpServerEndpoint.Relayed(
            ServerAddress.Tunnelled(_household, "vault"), through, generation: 1, opening: opening);

        await using var agent = await McpClientManager.CreateAsync(
            "jonas", "fran", "test", [endpoint], new McpClientHandlers());

        opening.IsConnected.ShouldBeFalse("the mount was asked for");
        agent.DialledServers.ShouldBeEmpty();
        agent.Tools.ShouldBeEmpty();
        agent.LeftOut.ShouldBe([new McpClientManager.LeftOutServer(ServerAddress.Tunnelled(_household, "vault"), Dropped: true)]);
    }

    [Theory]
    [InlineData(Kind.Household)]
    [InlineData(Kind.Outpost)]
    public async Task ASessionThatReachedEverything_IsKeptThroughAPause(Kind kind)
    {
        await using var server = await StartAsync(kind);
        var opening = await OpenAsync(kind);
        await using var agent = Agent();
        var conversation = await agent.CreateSessionAsync();
        await TurnAsync(agent, conversation);
        var built = _held.Count(RequestMethods.ServerDiscover);

        for (var i = 0; i < 2; i++)
        {
            await PauseAsync(opening);
            await CarryOnAsync(opening);
            await TurnAsync(agent, conversation);
        }

        IsOffered(2, kind).ShouldBeTrue();
        _held.Count(RequestMethods.ServerDiscover).ShouldBe(built, "nothing about what it reaches has changed");
    }

    // An outpost that was there and did not answer is not asked again in the session (ADR 0027). Until
    // the relay notices a silent drop, though, that is just what one looks like, so once its tunnel has
    // been carried on it is worth asking.
    [Fact]
    public async Task AnOutpostThatDidNotAnswer_IsAskedAgainOnlyOnceItsTunnelHasBeenCarriedOn()
    {
        await using var server = await StartAsync(Kind.Outpost);
        var opening = await OpenAsync(Kind.Outpost);
        await using var agent = Agent();
        var conversation = await agent.CreateSessionAsync();
        _held.Failing = true;
        await TurnAsync(agent, conversation);
        _held.Failing = false;
        var asked = _held.Total;

        await TurnAsync(agent, conversation);
        _held.Total.ShouldBe(asked, "it was there, and did not answer");

        await PauseAsync(opening);
        await CarryOnAsync(opening);
        await TurnAsync(agent, conversation);

        IsOffered(0, Kind.Outpost).ShouldBeFalse();
        IsOffered(1, Kind.Outpost).ShouldBeFalse();
        IsOffered(2, Kind.Outpost).ShouldBeTrue();
        _relay.Registry.Find(_household, NameOf(Kind.Outpost)).ShouldBeSameAs(opening);
    }

    // A household's server that is there and fails is no machine that has gone: the session fails, as
    // it did.
    [Fact]
    public async Task AHouseholdServerThatFailsWhileItsTunnelIsThere_StillFailsTheSession()
    {
        await using var server = await StartAsync(Kind.Household);
        await OpenAsync(Kind.Household);
        await using var agent = Agent();
        var conversation = await agent.CreateSessionAsync();
        _held.Failing = true;

        await Should.ThrowAsync<Exception>(TurnAsync(agent, conversation));
    }
}

// What a session build makes of a tunnel that drops or closes at each thing it asks.
public class TunnelPausedStepsTests(RedisFixture redis) : TunnelPausedHarness(redis)
{
    // Everything a session build asks of a server, one at a time: its tunnel drops while it has been
    // asked and has not answered. Only that server is left out, whole, and nobody waits for it. It is
    // back before the next turn, with the same generation, which must not look like no change.
    public static TheoryData<string, Kind> Steps
    {
        get
        {
            var steps = new TheoryData<string, Kind>();
            foreach (var step in new[]
                     {
                         RequestMethods.ServerDiscover, RequestMethods.ToolsList, RequestMethods.PromptsList,
                         RequestMethods.PromptsGet, RequestMethods.ResourcesList, RequestMethods.ResourcesRead
                     })
            {
                steps.Add(step, Kind.Household);
                steps.Add(step, Kind.Outpost);
            }

            return steps;
        }
    }

    [Theory]
    [MemberData(nameof(Steps))]
    public async Task AServerWhoseTunnelDropsWhileASessionIsBuilt_IsLeftOutWhole_AndIsBackOnTheNextTurn(string step, Kind kind)
    {
        await using var server = await StartAsync(kind);
        var opening = await OpenAsync(kind);
        await using var agent = Agent();
        var conversation = await agent.CreateSessionAsync();
        _held.Hold(step);

        var turn = TurnAsync(agent, conversation);
        await Eventually.Until(() => _held.Reached, $"the build asks for {step}");
        await PauseAsync(opening);
        await turn.WaitAsync(_promptly);

        IsOffered(0, kind).ShouldBeFalse();
        OfflineIn(0).ShouldBe(kind == Kind.Household ? ["vault"] : []);
        _turns[0].Messages.ShouldNotBeEmpty("the turn went ahead without it");

        _held.Release();
        await CarryOnAsync(opening);
        await TurnAsync(agent, conversation).WaitAsync(_promptly);

        IsOffered(1, kind).ShouldBeTrue();
        OfflineIn(1).ShouldBeEmpty();
        _relay.Registry.Find(_household, NameOf(kind)).ShouldBeSameAs(opening);
    }

    // A close fails what was being asked, where a drop only leaves it waiting. A skill or a mount that
    // could not be read is otherwise only left out, and the rest of the server kept.
    [Theory]
    [MemberData(nameof(Steps))]
    public async Task AServerWhoseTunnelClosesWhileASessionIsBuilt_IsLeftOutWhole(string step, Kind kind)
    {
        await using var server = await StartAsync(kind);
        var opening = await OpenAsync(kind);
        await using var agent = Agent();
        var conversation = await agent.CreateSessionAsync();
        _held.Hold(step);

        var turn = TurnAsync(agent, conversation);
        await Eventually.Until(() => _held.Reached, $"the build asks for {step}");
        await Eventually.Settle();
        _link.Down = true;
        await opening.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.PolicyViolation, TunnelProtocol.Revoked);
        await turn.WaitAsync(_promptly);

        IsOffered(0, kind).ShouldBeFalse();
        OfflineIn(0).ShouldBe(kind == Kind.Household ? ["vault"] : []);
    }
}


internal static class MountCalls
{
    // The mount's answer, or why there is none, as one text.
    public static async Task<string> RemoveAsTextAsync(this McpFileSystemBackend mount, string path, CancellationToken ct) =>
        await mount.DeleteAsync(path, ct) switch
        {
            FsResult<FsRemoveResult>.Err { Error: var error } => $"{error.Message} {error.Hint}",
            var done => done.ToString()!
        };
}