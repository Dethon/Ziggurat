using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using Agent.App;
using Agent.Settings;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Tunnel;
using Domain.DTOs.Voice;
using Infrastructure.Clients.Channels;
using Infrastructure.Tunnels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;

namespace Tests.Integration.Tunnels;

// A household's channel whose tunnel is paused: its connection is the same one afterwards, with whatever
// was going over it. What would continue something waits. What would start something is answered at
// once, as by a channel that is not connected (ADR 0011).
public class TunnelledChannelPausedTests(RedisFixture redis) : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private const string AgentCredential = "agent-credential";
    private const string ServerName = "websearch";

    // How long a health check is given, and well short of it.
    private static readonly TimeSpan _checkWithin = TimeSpan.FromSeconds(2);

    // For a check, and the relay's pings, that a test is not about: neither gives up on a loaded machine.
    private static readonly TimeSpan _patiently = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _replyWithin = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _atOnce = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _promptly = TimeSpan.FromSeconds(15);

    private static readonly IReadOnlyList<AgentCatalogEntry> _catalog = [new AgentCatalogEntry("jonas", "Jonas", "the assistant")];
    private static readonly Account _fran = new("home", "fran");

    private Asked _asked = new();
    private AccountsServer _accounts = null!;
    private RelayHost _relay = null!;
    private CuttableLink _link = null!;
    private TunnelledChannelServer _server = null!;
    private McpChannelConnection _connection = null!;
    private ChannelConnectionHost _host = null!;
    private string _household = null!;

    public async Task InitializeAsync()
    {
        _accounts = await AccountsServer.StartAsync(s => s with
        {
            Callers = new Dictionary<string, string> { ["agent"] = AgentCredential },
            Redis = new() { ConnectionString = redis.ConnectionString }
        });
        _household = (await _accounts.MintOperatorAsync("Fran")).TenantId;
    }

    public async Task DisposeAsync()
    {
        await StopAsync();
        await _accounts.DisposeAsync();
    }

    // What StartAsync started, so a test can start again.
    private async Task StopAsync()
    {
        _asked.Release();
        await _host.StopAsync(CancellationToken.None);
        _host.Dispose();
        await _connection.DisposeAsync();
        await _server.DisposeAsync();
        await _link.DisposeAsync();
        await _relay.DisposeAsync();
    }

    // For longer than a check is given, so one made against it would have failed. Silent, neither end is
    // told of the drop, and the relay finds out by its pings alone.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnApprovalHeldThroughAPause_IsAskedOnce_AndAnsweredOnTheSameConnection(bool silent) =>
        (await LatencyBudget.HoldsOnceAsync(async () =>
        {
            // As long after the drop as protocol 2's pings take, against a check's bound, in a deployment; and the two
            // far enough apart that a loaded machine seldom turns them round. Where it did, the attempt says nothing.
            var checkWithin = _checkWithin * 3;
            var opening = await StartAsync(noticedWithin: checkWithin * (20.0 / 30), checkWithin: checkWithin);
            _asked.Hold(ChannelProtocol.RequestApprovalTool);
            var asking = _connection.AskApprovalAsync(Ask(), CancellationToken.None);
            await Eventually.Until(() => _asked.Reached, "the channel is asked");

            await DropAsync(opening, silent);
            await Task.Delay(checkWithin + _atOnce);
            opening.IsPaused.ShouldBeTrue();
            if (asking.IsCompleted)
            {
                await StopAsync();
                _asked = new Asked();
                return false;
            }

            await CarryOnAsync(opening);
            _asked.Release();

            (await asking.WaitAsync(_promptly)).ShouldBe(ToolApprovalResult.Approved);
            _asked.Count(ChannelProtocol.RequestApprovalTool).ShouldBe(1);
            _asked.Connects.ShouldBe(1, "it never connected again");
            return true;
        })).ShouldBeTrue("the drop was noticed before the check gave up");

    // Why the relay pings a tunnel that can be carried on as often as it does: noticed only after the
    // check has given up, a silent drop is taken for a server that has gone.
    [Fact]
    public async Task ADropNoticedOnlyAfterACheckGaveUp_EndsTheApproval()
    {
        var opening = await StartAsync(noticedWithin: _checkWithin * 10, checkWithin: _checkWithin);
        _asked.Hold(ChannelProtocol.RequestApprovalTool);
        var asking = _connection.AskApprovalAsync(Ask(), CancellationToken.None);
        await Eventually.Until(() => _asked.Reached, "the channel is asked");

        _link.Down = true;
        _link.Silence();

        await EndedByTheCheckAsync(asking, opening);
    }

    // A registration is a call like any other, and a silent drop under it is as silent. Waited for without a
    // bound, no check was ever made behind it, and the approval sat until the relay noticed (once in a loaded
    // run the drop caught the first registration's answer on its way back).
    [Fact]
    public async Task ADropWhileItsAgentsAreBeingRegistered_StillEndsTheApproval()
    {
        _asked.Hold(ChannelProtocol.RegisterAgentsTool);
        // The registration is given up and then the check, twice what the check alone takes: the relay is as
        // much slower to notice.
        var opening = await StartAsync(noticedWithin: _checkWithin * 20, registered: false, checkWithin: _checkWithin);
        await Eventually.Until(() => _asked.Count(ChannelProtocol.RegisterAgentsTool) > 0, "its agents are being registered");
        _asked.Hold(ChannelProtocol.RequestApprovalTool);
        var asking = _connection.AskApprovalAsync(Ask(), CancellationToken.None);
        await Eventually.Until(() => _asked.Count(ChannelProtocol.RequestApprovalTool) > 0, "the channel is asked");

        _link.Down = true;
        _link.Silence();

        await EndedByTheCheckAsync(asking, opening);
    }

    // It failed because the tunnel dropped under it, so it says nothing of the server, though by the time
    // it fails the tunnel is long back.
    [Fact]
    public async Task ACheckTheTunnelDroppedDuring_DecidesNothing_AndIsMadeAgain()
    {
        var opening = await StartAsync(checkWithin: _checkWithin);
        _asked.Hold(RequestMethods.ToolsList);
        await Eventually.Until(() => _asked.Reached, "a check is made");
        var checks = _asked.Count(RequestMethods.ToolsList);

        await DropAsync(opening);
        await CarryOnAsync(opening);
        await Eventually.Until(() => _asked.Count(RequestMethods.ToolsList) > checks, "it is made again");
        _asked.Release();

        await Task.Delay(_checkWithin);
        _asked.Connects.ShouldBe(1, "it never connected again");
        _connection.IsConnected.ShouldBeTrue();
    }

    // A reply on its way when a check fails has so long to be answered, and a pause is none of it.
    //
    // The pause has to begin inside that time, a second of the machine's own: one that stood still for ten
    // (once, in a loaded run) had ended the reply before the drop was made. Such an attempt says nothing
    // either way, and the claim is read off one where the pause came first.
    [Fact]
    public async Task APauseAfterAFailedCheck_IsNoPartOfHowLongAReplyHas() =>
        (await LatencyBudget.HoldsOnceAsync(async () =>
        {
            var opening = await StartAsync(checkWithin: _checkWithin);
            _asked.Hold(ChannelProtocol.SendReplyTool);
            var reply = _connection.SendReplyAsync(new SendReplyParams
            {
                ConversationId = "conv-1", Content = "a reply", ContentType = ReplyContentType.Text, IsComplete = true
            }, CancellationToken.None);
            await Eventually.Until(() => _asked.Reached, "it reaches the channel");
            _asked.Hold(RequestMethods.ToolsList);
            await Eventually.Until(() => _asked.Connects > 1, "a check fails, and it connects again");

            await DropAsync(opening);
            if (reply.IsCompleted)
            {
                await StopAsync();
                _asked = new Asked();
                return false;
            }

            await Task.Delay(_replyWithin * 2);
            reply.IsCompleted.ShouldBeFalse();
            await CarryOnAsync(opening);
            _asked.Release();

            await reply.WaitAsync(_promptly);
            _server.Replies.ShouldBe(["a reply"]);
            return true;
        })).ShouldBeTrue("the tunnel paused while the reply still had time");

    [Fact]
    public async Task WhatTheServerQueuesDuringAPause_ArrivesOnceAndInOrder()
    {
        var opening = await StartAsync();
        var messages = new ConcurrentQueue<string>();
        var alerts = new ConcurrentQueue<string>();
        using var stopping = new CancellationTokenSource();
        var reading = Task.WhenAll(
            ReadAsync(_connection.Messages, m => messages.Enqueue(m.Content), stopping.Token),
            ReadAsync(_connection.Alerts, a => alerts.Enqueue(((AlertSignal.Ring)a).Alert.Text), stopping.Token));
        // Asked to poll is not yet polled: the emitter has nobody to queue for until the channel has begun to.
        await Eventually.Until(() => _server.Emitter.EmitIfLive(Message("before")), "it polls");
        await Eventually.Until(() => messages.Contains("before"), "what is queued reaches it");
        await DropAsync(opening);

        (await _server.Emitter.EmitAsync(Message("one"))).ShouldBeTrue();
        (await _server.Emitter.EmitAsync(Message("two"))).ShouldBeTrue();
        (await _server.Emitter.EmitCancelAsync(new ChannelCancelNotification { ConversationId = "conv-1" })).ShouldBeTrue();
        (await _server.Emitter.EmitAlertAsync(Raised("pasta"))).ShouldBeTrue();
        (await _server.Emitter.EmitAsync(Message("three"))).ShouldBeTrue();
        (await _server.Emitter.EmitAlertAsync(Raised("rice"))).ShouldBeTrue();
        await Eventually.Settle();
        messages.ShouldBe(["before"]);
        await CarryOnAsync(opening);

        await Eventually.Until(() => messages.Count >= 5 && alerts.Count >= 2, "they arrive");
        await Eventually.Settle();
        messages.ShouldBe(["before", "one", "two", "/cancel", "three"]);
        alerts.ShouldBe(["pasta", "rice"]);
        await stopping.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(reading);
    }

    [Fact]
    public async Task WhatWouldStartSomething_IsAnsweredAtOnceAsByAChannelNotConnected()
    {
        var opening = await StartAsync();
        (await CreateAsync()).ShouldNotBeNull();
        _connection.IsConnected.ShouldBeTrue();
        ((IChannelConnection)_connection).Link.ShouldNotBeNull().IsConnected.ShouldBeTrue();
        await DropAsync(opening);

        _connection.IsConnected.ShouldBeFalse();
        ((IChannelConnection)_connection).Link.ShouldNotBeNull().IsConnected.ShouldBeFalse();
        (await CreateAsync().WaitAsync(_atOnce)).ShouldBeNull();
        (await _connection.OfferApprovalAsync(Ask(), CancellationToken.None).WaitAsync(_atOnce)).ShouldBeNull();
        (await _connection.OfferAlertAsync(Alert("pasta"), CancellationToken.None).WaitAsync(_atOnce)).ShouldBe(AlertAnswer.NotNow);
        await CarryOnAsync(opening);

        _asked.Count(ChannelProtocol.CreateConversationTool).ShouldBe(1, "nothing of it arrives later");
        _asked.Count(ChannelProtocol.OfferApprovalTool).ShouldBe(0);
        _asked.Count(ChannelProtocol.OfferAlertTool).ShouldBe(0);
        (await CreateAsync().WaitAsync(_promptly)).ShouldNotBeNull();
        (await _connection.OfferApprovalAsync(Ask(), CancellationToken.None).WaitAsync(_promptly)).ShouldBe(ToolApprovalResult.Approved);
        (await _connection.OfferAlertAsync(Alert("pasta"), CancellationToken.None).WaitAsync(_promptly)).ShouldBe(AlertAnswer.Dismissed);
    }

    // Others of the same fan-out wait for a conversation being made here, whenever its tunnel drops.
    [Theory]
    [InlineData(ChannelProtocol.CreateConversationTool)]
    [InlineData(RequestMethods.ToolsList)]
    public async Task AConversationBeingStartedAsTheTunnelDrops_IsGivenUpAtOnce(string during)
    {
        var opening = await StartAsync();

        // Connected by hand, with nothing running it: a run registers its agents as it starts, and checks
        // the channel after, and either asks what is offered, which is then kept.
        await _host.StopAsync(CancellationToken.None);
        await _connection.ConnectAsync(opening.Endpoint, CancellationToken.None);
        _asked.Hold(during);
        var creating = CreateAsync();
        await Eventually.Until(() => _asked.Reached, $"it asks for {during}");

        await DropAsync(opening);

        (await creating.WaitAsync(_atOnce)).ShouldBeNull();
        _asked.Release();
        await CarryOnAsync(opening);
        (await CreateAsync().WaitAsync(_promptly)).ShouldNotBeNull();
    }

    [Fact]
    public async Task WhatContinuesSomething_WaitsAndIsDoneOnce()
    {
        var opening = await StartAsync();
        (await _connection.OfferApprovalAsync(Ask(), CancellationToken.None)).ShouldNotBeNull();
        await DropAsync(opening);

        var waiting = new List<Task>
        {
            _connection.AskApprovalAsync(Ask(), CancellationToken.None),
            _connection.SettleApprovalAsync("approval-1", ToolApprovalResult.Approved, CancellationToken.None),
            _connection.SettleAlertAsync("alert-1", dismissed: true, CancellationToken.None),
            _connection.SendReplyAsync(new SendReplyParams
            {
                ConversationId = "conv-1", Content = "a reply", ContentType = ReplyContentType.Text, IsComplete = true
            }, CancellationToken.None)
        };
        await Eventually.Settle();
        waiting.ShouldAllBe(w => !w.IsCompleted);
        await CarryOnAsync(opening);

        await Task.WhenAll(waiting).WaitAsync(_promptly);
        _asked.Count(ChannelProtocol.RequestApprovalTool).ShouldBe(1);
        _asked.Count(ChannelProtocol.SettleApprovalTool).ShouldBe(1);
        _asked.Count(ChannelProtocol.SettleAlertTool).ShouldBe(1);
        _server.Replies.ShouldBe(["a reply"]);
    }

    // As it always did, and the server's next opening is a connection of its own.
    [Fact]
    public async Task AnApprovalWhoseTunnelClosesDuringItsPause_Fails_AndTheNextOpeningIsANewConnection()
    {
        var opening = await StartAsync();
        _asked.Hold(ChannelProtocol.RequestApprovalTool);
        var asking = _connection.AskApprovalAsync(Ask(), CancellationToken.None);
        await Eventually.Until(() => _asked.Reached, "the channel is asked");
        await DropAsync(opening);

        await opening.CloseAsync(WebSocketCloseStatus.PolicyViolation, TunnelProtocol.Replaced);

        await Task.WhenAny(asking).WaitAsync(_promptly);
        asking.IsCompletedSuccessfully.ShouldBeFalse();
        _asked.Release();
        _link.Down = false;
        await Eventually.Until(
            () => _relay.Registry.Find(_household, ServerName) is { } now && now != opening && _connection.IsConnected,
            "the channel is connected again");
        _asked.Connects.ShouldBeGreaterThan(1);
    }

    // ---- what the tests share

    // The relay notices a silent drop within this long.
    private async Task<OpenTunnel> StartAsync(TimeSpan? noticedWithin = null, bool registered = true, TimeSpan? checkWithin = null)
    {
        var pings = (noticedWithin ?? _patiently) / 2;
        _relay = await RelayHost.StartAsync(
            _accounts, AgentCredential, redis.ConnectionString, TestSigningKeys.Store(TestSigningKeys.Agent),
            new RecordingMetricsPublisher(),
            tunnel: new TunnelSettings { ResumableKeepAlive = pings, ResumableKeepAliveTimeout = pings });
        _link = new CuttableLink(_relay.Port);
        _connection = new McpChannelConnection(
            ServerName, healthCheckInterval: TimeSpan.FromMilliseconds(200),
            healthCheckTimeout: checkWithin ?? _patiently, callTokens: McpTestSecret.CallTokens, replyWithin: _replyWithin);
        _host = new ChannelConnectionHost(
            [new ChannelEndpoint { ChannelId = ServerName, Endpoint = ServerName }],
            [], () => _catalog, NullLogger<ChannelConnectionHost>.Instance,
            ownServers: _relay.ChannelServers, householdConnection: (_, _) => _connection);
        await _host.StartAsync(CancellationToken.None);

        var credential = (await _accounts.MintTunnelCredentialAsync(_household, ServerName)).Credential;
        _server = await TunnelledChannelServer.StartAsync(_link.Hub, credential, ServerName, mcp => mcp
            .WithTools<PersonTools>()
            .WithMessageFilters(filters => filters.AddIncomingFilter(next => async (context, ct) =>
            {
                if (context.JsonRpcMessage is JsonRpcRequest request)
                {
                    await _asked.OnAsync(request, ct);
                }

                await next(context, ct);
            })));
        await Eventually.Until(() => _server.IsAdmitted && _connection.IsConnected, "the channel is connected");
        if (registered)
        {
            await Eventually.Until(() => _server.Agents.Count > 0, "its agents are registered");
        }

        return _relay.Registry.Find(_household, ServerName)!;
    }

    // Ended by the check, before the relay noticed: whichever comes first is waited for, never a span (once
    // in a loaded run the check took longer than three times its bound), and the relay noticing first is a pause.
    private async Task EndedByTheCheckAsync(Task asking, OpenTunnel opening)
    {
        await Eventually.Until(() => asking.IsCompleted || opening.IsPaused, "the approval to end or the tunnel to pause");
        opening.IsPaused.ShouldBeFalse("the relay noticed the drop before the check gave up");
        asking.IsCompletedSuccessfully.ShouldBeFalse();
        _asked.Release();
        await CarryOnAsync(opening);
        await Eventually.Until(() => _asked.Connects > 1, "it connects again");
    }

    private async Task DropAsync(OpenTunnel opening, bool silent = false)
    {
        _link.Down = true;
        if (silent)
        {
            _link.Silence();
        }
        else
        {
            _link.Cut();
        }

        await Eventually.Until(() => opening.IsPaused, "the relay notices");
    }

    private async Task CarryOnAsync(OpenTunnel opening)
    {
        _link.Down = false;
        _link.Cut();
        await Eventually.Until(() => opening.IsConnected, "the tunnel is carried on");
    }

    private static async Task ReadAsync<T>(IAsyncEnumerable<T> from, Action<T> read, CancellationToken ct)
    {
        await foreach (var item in from.WithCancellation(ct))
        {
            read(item);
        }
    }

    private Task<string?> CreateAsync() => _connection.CreateConversationAsync(
        "jonas", "A topic", "fran", "hello", address: null, existingConversationId: null, principal: null, group: false, turnKey: null,
        CancellationToken.None);

    private static ApprovalAsk Ask() => ApprovalAsk.For(
        "conv-1", [new ToolApprovalRequest(null, "some_tool", new Dictionary<string, object?>())],
        new ConversationContext("jonas", "conv-1", "fran", new ReplyTarget(ServerName, "conv-1"),
            Principal: new Principal(ServerName, "fran", _fran)));

    private static ChannelMessageNotification Message(string content) => new()
    {
        ConversationId = "conv-1", Sender = "fran", Content = content, AgentId = "jonas"
    };

    private static ChannelAlertNotification Raised(string text) => new()
    {
        AlertId = ChannelAlertNotification.NewId(),
        TenantId = _fran.TenantId,
        People = [_fran],
        Text = text,
        Kind = AnnounceKind.Timer,
        EndsAt = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(2),
        ChannelsFrom = DateTimeOffset.UtcNow
    };

    private static OfferAlertParams Alert(string text) => new()
    {
        AlertId = Guid.NewGuid().ToString("N"),
        Owner = _fran,
        Text = text,
        AgentId = "jonas",
        RingsFor = TimeSpan.FromMinutes(2)
    };

    // What the server was asked, a tool by its name, and the one thing it does not answer until it is let.
    private sealed class Asked
    {
        private readonly ConcurrentQueue<string> _all = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _held = new();

        public bool Reached { get; private set; }

        public int Count(string what) => _all.Count(asked => asked == what);

        // By either handshake: a client whose server/discover is five seconds without an answer goes on to initialize.
        public int Connects => Count(RequestMethods.ServerDiscover) + Count(RequestMethods.Initialize);

        public void Hold(string what)
        {
            Reached = false;
            _held[what] = Create();
        }

        public void Release()
        {
            foreach (var what in _held.Keys)
            {
                if (_held.TryRemove(what, out var held))
                {
                    held.TrySetResult();
                }
            }
        }

        public async Task OnAsync(JsonRpcRequest request, CancellationToken ct)
        {
            var what = request.Method == RequestMethods.ToolsCall
                ? request.Params!["name"]!.GetValue<string>()
                : request.Method;
            _all.Enqueue(what);
            if (_held.TryGetValue(what, out var held))
            {
                Reached = true;
                await held.Task.WaitAsync(ct);
            }
        }

        private static TaskCompletionSource Create() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // A channel with a person at it who says yes to everything.
    [McpServerToolType]
    private sealed class PersonTools
    {
        [McpServerTool(Name = ChannelProtocol.RequestApprovalTool)]
        public static string Request(string conversationId, JsonElement requests) => "approved";

        [McpServerTool(Name = ChannelProtocol.OfferApprovalTool)]
        public static string Offer(string approvalId) => "approved";

        [McpServerTool(Name = ChannelProtocol.SettleApprovalTool)]
        public static string Settle(string approvalId) => "ok";

        [McpServerTool(Name = ChannelProtocol.OfferAlertTool)]
        public static string OfferAlert(string alertId) => ChannelProtocol.AlertDismissed;

        [McpServerTool(Name = ChannelProtocol.SettleAlertTool)]
        public static string SettleAlert(string alertId) => "ok";
    }
}