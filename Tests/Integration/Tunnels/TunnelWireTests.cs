using System.Buffers.Binary;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Domain.DTOs.Tunnel;
using Domain.Security;
using Domain.Security.Signing;
using Infrastructure.Tunnels;
using Mcp.Hosting.Tunnel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit;

namespace Tests.Integration.Tunnels;

// What a tunnel says to a peer that is not this code: one from before protocol 2, whose tunnel must be
// the one it always was, and one that breaks the protocol. Each end is the real thing, and the other is
// a WebSocket the test holds. Everything between two real ends is told at the round trip instead.
public class TunnelWireTests(RedisFixture redis) : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private const string AgentCredential = "agent-credential";
    private const string ServerName = "vault";
    private const string EchoTag = "echo";
    private const byte Open = 1;
    private const byte Data = 2;
    private const byte Close = 3;
    private const byte Reset = 4;
    private const byte Ack = 5;
    private const byte Credit = 6;

    private static readonly TimeSpan _promptly = TimeSpan.FromSeconds(15);

    private readonly string _keyDirectory = Path.Combine(Path.GetTempPath(), "tunnel-tests", Guid.NewGuid().ToString("N"));
    private AccountsServer _accounts = null!;
    private RelayHost _relay = null!;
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
        _relay = await RelayHost.StartAsync(
            _accounts, AgentCredential, redis.ConnectionString,
            SigningKeyStore.Open(new SigningKeySettings { KeyDirectory = _keyDirectory }), new RecordingMetricsPublisher());
    }

    public async Task DisposeAsync()
    {
        await _relay.DisposeAsync();
        await _accounts.DisposeAsync();
        Directory.Delete(_keyDirectory, recursive: true);
    }

    [Fact]
    public async Task ARelay_SpeaksToAnOlderServerAsItAlwaysDid()
    {
        await using var server = await Peer.DialAsync(_relay, _credential, offers: null);
        (await server.ControlAsync()).ShouldNotBeNull().AsObject()
            .Select(p => p.Key).ShouldBe(["type", "tenantId", "serverName", "audience", "keys"]);
        await Eventually.Until(() => _relay.Registry.Find(_household, ServerName) is not null, "the tunnel opens");

        await using var stream = await _relay.Registry.Find(_household, ServerName)!.OpenStreamAsync("mcp", CancellationToken.None);
        var (open, id, _) = await server.FrameAsync();
        open.ShouldBe(Open);
        await stream.WriteAsync("asked"u8.ToArray());
        (await server.FrameAsync()).Payload.ShouldBe("asked"u8.ToArray());
        await ReadMuchAsync(server, stream, id);

        // Nothing but what was asked for came of reading all of that, and the tunnel is still there.
        await stream.WriteAsync("again"u8.ToArray());
        var (frame, _, payload) = await server.FrameAsync();
        (frame, Encoding.UTF8.GetString(payload)).ShouldBe((Data, "again"));
    }

    [Fact]
    public async Task AServer_SpeaksToAnOlderRelayAsItAlwaysDid()
    {
        await using var echo = new EchoListener();
        await using var hub = await Hub.StartAsync();
        await using var server = await StartAsync(hub, echo);
        await using var relay = await hub.AcceptAsync();
        relay.Offered.ShouldBe("2");
        await relay.SendAsync(Admitted());

        await relay.SendAsync(Open, 1, Encoding.UTF8.GetBytes(EchoTag));
        var chunk = new byte[16 * 1024];
        for (var i = 0; i < 4 * 64; i++)
        {
            await relay.SendAsync(Data, 1, chunk);
            for (var left = chunk.Length; left > 0;)
            {
                var (frame, _, payload) = await relay.FrameAsync();
                frame.ShouldBe(Data, "nothing but the echo comes back, however much of it there is");
                left -= payload.Length;
            }
        }
    }

    // Either end may be the older one, or be held to the first protocol by its settings.
    [Fact]
    public async Task ATunnelEitherEndOfWhichIsHeldToTheFirstProtocol_StillCarriesCalls()
    {
        foreach (var (server, relay) in new[] { (TunnelProtocol.Plain, TunnelProtocol.Resumable), (TunnelProtocol.Resumable, TunnelProtocol.Plain) })
        {
            await using var echo = new EchoListener();
            await using var host = await RelayHost.StartAsync(
                _accounts, AgentCredential, redis.ConnectionString,
                SigningKeyStore.Open(new SigningKeySettings { KeyDirectory = _keyDirectory }), new RecordingMetricsPublisher(),
                tunnel: new TunnelSettings { Protocol = relay });
            await using var tunnelled = await TunnelledServer.StartAsync(
                host.Hub, _credential, ServerName,
                elsewhere: new Dictionary<string, int> { [EchoTag] = echo.Port },
                tunnel: settings => settings with { Protocol = server });
            await Eventually.Until(() => host.Registry.Find(_household, ServerName) is not null, "the tunnel opens");

            await using var stream = await host.Registry.Find(_household, ServerName)!.OpenStreamAsync(EchoTag, CancellationToken.None);
            var sent = new byte[8 * 1024 * 1024];
            Random.Shared.NextBytes(sent);
            var writing = Task.Run(async () => await stream.WriteAsync(sent));
            var received = new byte[sent.Length];
            await stream.ReadExactlyAsync(received).AsTask().WaitAsync(TimeSpan.FromMinutes(1));
            await writing;

            received.ShouldBe(sent);
        }
    }

    public static TheoryData<string, byte, uint, byte[]> Violations => new()
    {
        { "a credit of nothing", Credit, 1, new byte[4] },
        { "a negative credit", Credit, 1, [0xff, 0xff, 0xff, 0xff] },
        { "more credit than was ever used", Credit, 1, [0x7f, 0xff, 0xff, 0xff] },
        { "a credit too short to read", Credit, 1, [1] },
        { "a credit too short to read, for a stream that has ended", Credit, 99, [1] },
        { "an ack for messages never sent", Ack, 0, [0, 0, 0, 0, 0, 0, 1, 0] },
        { "a negative ack", Ack, 0, [0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff] },
        { "an ack too short to read", Ack, 0, [1] }
    };

    [Theory]
    [MemberData(nameof(Violations))]
    public async Task APeerThatBreaksTheProtocol_HasItsTunnelClosed(string how, byte frame, uint id, byte[] payload)
    {
        await using var server = await OpenedAsync();
        await using var stream = await _relay.Registry.Find(_household, ServerName)!.OpenStreamAsync("mcp", CancellationToken.None);
        (await server.FrameAsync()).Frame.ShouldBe(Open);

        await server.SendAsync(frame, id, payload);

        (await server.ClosedAsync()).ShouldBe(TunnelProtocol.Violated, how);
        await Eventually.Until(() => _relay.Registry.Find(_household, ServerName) is null, "the tunnel is gone");
    }

    [Fact]
    public async Task APeerThatSendsPastAStreamsWindow_HasItsTunnelClosed()
    {
        await using var server = await OpenedAsync();
        await using var unread = await _relay.Registry.Find(_household, ServerName)!.OpenStreamAsync("mcp", CancellationToken.None);
        var (_, id, _) = await server.FrameAsync();

        var chunk = new byte[32 * 1024];
        for (var i = 0; i < 70; i++)
        {
            await server.SendAsync(Data, id, chunk);
        }

        (await server.ClosedAsync()).ShouldBe(TunnelProtocol.Violated);
    }

    // A credit may cross the close of the stream it is for.
    [Fact]
    public async Task ACreditForAStreamThatHasEnded_IsIgnored()
    {
        await using var server = await OpenedAsync();
        var tunnel = _relay.Registry.Find(_household, ServerName)!;
        var first = await tunnel.OpenStreamAsync("mcp", CancellationToken.None);
        var (_, id, _) = await server.FrameAsync();
        await first.DisposeAsync();
        (await server.FrameAsync()).ShouldBe((Close, id, Array.Empty<byte>()), new FrameComparer());

        await server.SendAsync(Credit, id, [0, 0, 1, 0]);

        await using var second = await tunnel.OpenStreamAsync("mcp", CancellationToken.None);
        (await server.FrameAsync()).Frame.ShouldBe(Open);
    }

    // However little is said, what has arrived is acknowledged, so what an idle tunnel keeps empties.
    [Fact]
    public async Task WhatHasArrived_IsAcknowledgedThoughNothingElseIsSaid()
    {
        await using var server = await OpenedAsync();

        await server.SendAsync(Reset, 99, "nobody's"u8.ToArray());
        await server.SendAsync(Reset, 101, "nobody's"u8.ToArray());

        await Eventually.Until(() => server.Acknowledged == 2, "both are acknowledged");
    }

    // A server on protocol 2 that the test plays.
    private async Task<Peer> OpenedAsync()
    {
        var server = await Peer.DialAsync(_relay, _credential, offers: "2");
        var resume = (await server.ControlAsync()).ShouldNotBeNull()["resume"].ShouldNotBeNull();
        resume["id"]!.GetValue<string>().Length.ShouldBe(64, "256 bits");
        resume["wait"]!.GetValue<string>().ShouldBe("00:01:00");
        await Eventually.Until(() => _relay.Registry.Find(_household, ServerName) is not null, "the tunnel opens");
        return server;
    }

    // Far more than any window, read as it comes.
    private static async Task ReadMuchAsync(Peer peer, TunnelStream stream, uint id)
    {
        var chunk = new byte[32 * 1024];
        var buffer = new byte[chunk.Length];
        for (var i = 0; i < 4 * 64; i++)
        {
            await peer.SendAsync(Data, id, chunk);
            await stream.ReadExactlyAsync(buffer).AsTask().WaitAsync(_promptly);
        }
    }

    private static string Admitted() =>
        new JsonObject
        {
            ["type"] = "admitted", ["tenantId"] = "casa", ["serverName"] = ServerName,
            ["audience"] = "vault.casa.tunnel", ["keys"] = """{"keys":[]}"""
        }.ToJsonString();

    private static Task<TunnelledServer> StartAsync(Hub hub, EchoListener echo) =>
        TunnelledServer.StartAsync(
            hub.Address, "a credential", ServerName,
            elsewhere: new Dictionary<string, int> { [EchoTag] = echo.Port });

    private sealed class FrameComparer : IEqualityComparer<(byte Frame, uint Id, byte[] Payload)>
    {
        public bool Equals((byte Frame, uint Id, byte[] Payload) x, (byte Frame, uint Id, byte[] Payload) y) =>
            x.Frame == y.Frame && x.Id == y.Id && x.Payload.SequenceEqual(y.Payload);

        public int GetHashCode((byte Frame, uint Id, byte[] Payload) frame) => HashCode.Combine(frame.Frame, frame.Id);
    }

    // One end of a tunnel as bytes. What arrives is read all the time, so an ack is noted and passed
    // over, and a close is answered, whatever the test is waiting for.
    private sealed class Peer : IAsyncDisposable
    {
        private readonly WebSocket _socket;
        private readonly TaskCompletionSource? _done;
        private readonly Channel<(WebSocketMessageType Type, byte[] Bytes)> _arrived =
            Channel.CreateUnbounded<(WebSocketMessageType, byte[])>();
        private readonly Task _reading;
        private long _acknowledged;

        public Peer(WebSocket socket, string? offered, TaskCompletionSource? done)
        {
            _socket = socket;
            Offered = offered;
            _done = done;
            _reading = ReadAsync();
        }

        public string? Offered { get; }

        public long Acknowledged => Interlocked.Read(ref _acknowledged);

        public static async Task<Peer> DialAsync(RelayHost relay, string credential, string? offers)
        {
            var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Authorization", SharedSecret.Header(credential));
            socket.Options.SetRequestHeader(TunnelProtocol.ServerHeader, ServerName);
            if (offers is not null)
            {
                socket.Options.SetRequestHeader(TunnelProtocol.ProtocolHeader, offers);
            }

            await socket.ConnectAsync(new Uri(relay.Hub), CancellationToken.None);
            return new Peer(socket, null, null);
        }

        public Task SendAsync(string control) =>
            _socket.SendAsync(Encoding.UTF8.GetBytes(control), WebSocketMessageType.Text, true, CancellationToken.None);

        public async Task SendAsync(byte frame, uint id, byte[] payload)
        {
            var message = new byte[5 + payload.Length];
            message[0] = frame;
            BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(1), id);
            payload.CopyTo(message, 5);
            try
            {
                await _socket.SendAsync(message, WebSocketMessageType.Binary, true, CancellationToken.None);
            }
            catch (WebSocketException)
            {
                // Closed on what was sent before this, which is what the test asks about.
            }
        }

        public async Task<JsonNode?> ControlAsync()
        {
            var (type, bytes) = await _arrived.Reader.ReadAsync().AsTask().WaitAsync(_promptly);
            type.ShouldBe(WebSocketMessageType.Text);
            return JsonNode.Parse(bytes);
        }

        public async Task<(byte Frame, uint Id, byte[] Payload)> FrameAsync()
        {
            var (type, bytes) = await _arrived.Reader.ReadAsync().AsTask().WaitAsync(_promptly);
            type.ShouldBe(WebSocketMessageType.Binary);
            return (bytes[0], BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(1)), bytes[5..]);
        }

        public async Task<string?> ClosedAsync()
        {
            await _reading.WaitAsync(_promptly);
            return _socket.CloseStatusDescription;
        }

        private async Task ReadAsync()
        {
            var buffer = new byte[64 * 1024];
            try
            {
                while (true)
                {
                    using var message = new MemoryStream();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await _socket.ReceiveAsync(buffer, CancellationToken.None);
                        message.Write(buffer, 0, result.Count);
                    }
                    while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
                        return;
                    }

                    var bytes = message.ToArray();
                    if (result.MessageType == WebSocketMessageType.Binary && bytes[0] == Ack && Offered is null)
                    {
                        Interlocked.Exchange(ref _acknowledged, BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(5)));
                        continue;
                    }

                    _arrived.Writer.TryWrite((result.MessageType, bytes));
                }
            }
            catch (Exception ex) when (TunnelSocket.IsGone(ex))
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            _socket.Abort();
            await _reading;
            _socket.Dispose();
            _done?.TrySetResult();
        }
    }

    // A hub that is only a WebSocket endpoint: what a server connects to, and the test answers.
    private sealed class Hub : IAsyncDisposable
    {
        private readonly Channel<Peer> _peers = Channel.CreateUnbounded<Peer>();
        private WebApplication _app = null!;
        private int _port;

        public string Address => $"ws://localhost:{_port}{TunnelProtocol.Path}";

        public static async Task<Hub> StartAsync()
        {
            var hub = new Hub();
            (hub._port, hub._app) = await TestPort.StartWebAsync(port =>
            {
                var builder = WebApplication.CreateBuilder();
                builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
                var app = builder.Build();
                app.UseWebSockets();
                app.Map(TunnelProtocol.Path, async (HttpContext http) =>
                {
                    var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    hub._peers.Writer.TryWrite(new Peer(
                        await http.WebSockets.AcceptWebSocketAsync(),
                        http.Request.Headers[TunnelProtocol.ProtocolHeader].ToString(),
                        done));
                    await done.Task.WaitAsync(http.RequestAborted).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                });
                return app;
            });
            return hub;
        }

        public Task<Peer> AcceptAsync() => _peers.Reader.ReadAsync().AsTask().WaitAsync(_promptly);

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            TestPort.Release(_port);
        }
    }
}