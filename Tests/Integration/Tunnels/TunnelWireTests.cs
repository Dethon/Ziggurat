using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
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

using static Tests.Integration.Tunnels.TunnelFrames;

namespace Tests.Integration.Tunnels;

// What a tunnel says to a peer that is not this code: one from before protocol 2, whose tunnel must be
// the one it always was, and one that breaks the protocol. Each end is the real thing, and the other is
// a WebSocket the test holds. Everything between two real ends is told at the round trip instead.
public class TunnelWireTests(RedisFixture redis) : IClassFixture<RedisFixture>, IAsyncLifetime
{
    private const string AgentCredential = "agent-credential";
    private const string ServerName = "vault";
    private const string EchoTag = "echo";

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
        await using var server = await TunnelPeer.DialAsync(_relay, _credential, ServerName, offers: null);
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
        await using var hub = await TunnelHub.StartAsync(showsAcks: true);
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

    // The relay says how much it has had and sends what the server has not: a message the server had is
    // never sent again, and one it had not is, in its place.
    [Fact]
    public async Task AServerThatCarriesOn_IsSentOnlyWhatItHasNotHad()
    {
        await using var first = await OpenedAsync();
        var tunnel = _relay.Registry.Find(_household, ServerName)!;
        await using var stream = await tunnel.OpenStreamAsync("mcp", CancellationToken.None);
        foreach (var word in new[] { "one", "two", "three" })
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(word));
        }

        var (_, id, _) = await first.FrameAsync();
        await first.FrameAsync();
        await first.SendAsync(Data, id, "back"u8.ToArray());
        await ReadAsync(stream, "back");
        await first.DisposeAsync();

        // It had the open and "one".
        await using var second = await ResumedAsync(first.Id, received: 2, attempt: 1);
        (await second.ControlAsync()).ShouldNotBeNull().ToJsonString().ShouldBe("""{"type":"resumed","received":1}""");
        Encoding.UTF8.GetString((await second.FrameAsync()).Payload).ShouldBe("two");
        Encoding.UTF8.GetString((await second.FrameAsync()).Payload).ShouldBe("three");
        await stream.WriteAsync("four"u8.ToArray());
        Encoding.UTF8.GetString((await second.FrameAsync()).Payload).ShouldBe("four");
        _relay.Registry.Find(_household, ServerName).ShouldBeSameAs(tunnel);
    }

    // Whoever opened a stream is the client of what it carries, and one that has hung up no longer wants
    // what it asked for: what of it had not arrived does not arrive later. Its messages are still there,
    // emptied, so both ends go on counting alike. `had` is what the server says has reached it: the open,
    // a part of what was written, or all of it with every ack lost.
    [Theory]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(2, true, false)]
    [InlineData(4, false, false)]
    [InlineData(4, true, false)]
    [InlineData(1, false, true)]
    public async Task AStreamItsOpenerEnds_SendsNothingMoreOfWhatItWrote(int had, bool reset, bool writtenWhilePaused)
    {
        await using var first = await OpenedAsync();
        var tunnel = _relay.Registry.Find(_household, ServerName)!;
        var stream = await tunnel.OpenStreamAsync("mcp", CancellationToken.None);
        var (_, id, _) = await first.FrameAsync();
        if (writtenWhilePaused)
        {
            await PausedAsync(first, tunnel);
        }

        foreach (var word in new[] { "one", "two", "three" })
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(word));
            if (!writtenWhilePaused)
            {
                Encoding.UTF8.GetString((await first.FrameAsync()).Payload).ShouldBe(word);
            }
        }

        if (!writtenWhilePaused)
        {
            await PausedAsync(first, tunnel);
        }

        if (reset)
        {
            stream.Reset("enough");
        }

        await stream.DisposeAsync();
        await using var second = await ResumedAsync(first.Id, had, attempt: 1);
        (await second.ControlAsync()).ShouldNotBeNull()["type"]!.GetValue<string>().ShouldBe("resumed");

        for (var i = had; i < 4; i++)
        {
            (await second.FrameAsync()).ShouldSatisfyAllConditions(
                f => f.Frame.ShouldBe(Data), f => f.Id.ShouldBe(id), f => f.Payload.ShouldBeEmpty());
        }

        (await second.FrameAsync()).Frame.ShouldBe(reset ? Reset : Close);
        await using var next = await tunnel.OpenStreamAsync("mcp", CancellationToken.None);
        (await second.FrameAsync()).Frame.ShouldBe(Open);

        // The open, three messages, the end and the next open: that many can have arrived, and no more.
        await second.SendAsync(Ack, 0, Count(6));
        await Eventually.Until(() => tunnel.Outstanding == 0, "all of it is let go of");
        tunnel.IsConnected.ShouldBeTrue();
        await second.SendAsync(Ack, 0, Count(7));
        (await second.ClosedAsync()).ShouldBe(TunnelProtocol.Violated);
    }

    // Whichever came first. Ended while the tunnel seemed connected, it may never have reached the other
    // end: the connection can have been dead all along.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStreamItsOpenerEndedBeforeTheDrop_SendsNothingMoreOfWhatItWrote(bool reset)
    {
        await using var first = await OpenedAsync();
        var tunnel = _relay.Registry.Find(_household, ServerName)!;
        var stream = await tunnel.OpenStreamAsync("mcp", CancellationToken.None);
        await using var kept = await tunnel.OpenStreamAsync("mcp", CancellationToken.None);
        await stream.WriteAsync("given up"u8.ToArray());
        await kept.WriteAsync("kept"u8.ToArray());
        if (reset)
        {
            stream.Reset("enough");
        }

        await stream.DisposeAsync();
        await SettledAsync(tunnel);
        await PausedAsync(first, tunnel);

        // Both opens had arrived, and nothing after them.
        await using var second = await ResumedAsync(first.Id, received: 2, attempt: 1);
        (await second.ControlAsync()).ShouldNotBeNull()["type"]!.GetValue<string>().ShouldBe("resumed");
        (await second.FrameAsync()).Payload.ShouldBeEmpty();
        Encoding.UTF8.GetString((await second.FrameAsync()).Payload).ShouldBe("kept");
        (await second.FrameAsync()).Frame.ShouldBe(reset ? Reset : Close);
    }

    // With no drop nothing is given up: what an opener wrote arrives whole, though it ends its stream
    // straight after, as it always did. A browser's last message before its page closes is one.
    [Fact]
    public async Task WhatAnOpenerWroteJustBeforeItEndedItsStream_ArrivesOverATunnelThatStayedConnected()
    {
        await using var server = await OpenedAsync();
        var tunnel = _relay.Registry.Find(_household, ServerName)!;
        for (var i = 0; i < 100; i++)
        {
            // Enough frames that the last are still queued as the stream ends.
            var stream = await tunnel.OpenStreamAsync("mcp", CancellationToken.None);
            await stream.WriteAsync(new byte[100 * 1024]);
            await stream.DisposeAsync();

            (await server.FrameAsync()).Frame.ShouldBe(Open);
            var arrived = 0;
            var frame = await server.FrameAsync();
            for (; frame.Frame == Data; frame = await server.FrameAsync())
            {
                arrived += frame.Payload.Length;
            }

            frame.Frame.ShouldBe(Close);
            arrived.ShouldBe(100 * 1024);
            await server.SendAsync(Ack, 0, Count((i + 1) * 6));
        }
    }

    // What a stream's opener gave up no longer takes up room that others are waiting for.
    [Fact]
    public async Task WhatItsOpenerGaveUp_MakesRoom()
    {
        await using var first = await OpenedAsync();
        var tunnel = _relay.Registry.Find(_household, ServerName)!;
        var given = await tunnel.OpenStreamAsync("mcp", CancellationToken.None);
        await using var other = await tunnel.OpenStreamAsync("mcp", CancellationToken.None);
        var (_, givenId, _) = await first.FrameAsync();
        var (_, otherId, _) = await first.FrameAsync();
        await PausedAsync(first, tunnel);
        await other.WriteAsync("before"u8.ToArray());
        var writing = given.WriteAsync(new byte[1024 * 1024]).AsTask();
        var waiting = other.WriteAsync("after"u8.ToArray()).AsTask();
        await Eventually.Settle();
        writing.IsCompleted.ShouldBeFalse();
        waiting.IsCompleted.ShouldBeFalse();

        await given.DisposeAsync();

        await Should.ThrowAsync<IOException>(writing.WaitAsync(_promptly));
        await waiting.WaitAsync(_promptly);
        await using var second = await ResumedAsync(first.Id, received: 2, attempt: 1);
        (await second.ControlAsync()).ShouldNotBeNull()["type"]!.GetValue<string>().ShouldBe("resumed");
        Encoding.UTF8.GetString((await second.FrameAsync()).Payload).ShouldBe("before", "another stream's is left alone");
        var frame = await second.FrameAsync();
        for (; frame.Frame == Data && frame.Payload.Length == 0; frame = await second.FrameAsync())
        {
        }

        // The room wakes the other stream before this one's close is queued, or after. Which of two streams
        // goes first is nobody's business, only that each has what is its own, in order.
        var rest = new[] { frame, await second.FrameAsync() };
        rest.Single(f => f.Frame == Close).Id.ShouldBe(givenId);
        var (_, id, payload) = rest.Single(f => f.Frame == Data);
        id.ShouldBe(otherId);
        Encoding.UTF8.GetString(payload).ShouldBe("after");
    }

    // Nor does what had been written and not acknowledged. It is let go of as the little it has become, so
    // counted as what it was it would take up that room for as long as the tunnel lasts.
    [Fact]
    public async Task WhatItsOpenerGaveUpAfterItWasWritten_MakesRoom()
    {
        await using var server = await OpenedAsync();
        var tunnel = _relay.Registry.Find(_household, ServerName)!;
        var streams = new List<TunnelStream>();
        for (var i = 0; i < 3; i++)
        {
            streams.Add(await tunnel.OpenStreamAsync("mcp", CancellationToken.None));
        }

        // As much as may be kept, which is two windows: all of it written, and none of it acknowledged.
        var filling = streams.Take(2).Select(s => s.WriteAsync(new byte[4 * 1024 * 1024]).AsTask()).ToList();
        await SettledAsync(tunnel);
        await PausedAsync(server, tunnel);
        var waiting = streams[2].WriteAsync("after"u8.ToArray()).AsTask();
        await Eventually.Settle();
        waiting.IsCompleted.ShouldBeFalse();

        await streams[0].DisposeAsync();

        await waiting.WaitAsync(_promptly);
        await streams[1].DisposeAsync();
        await Task.WhenAll(filling.Select(f => Should.ThrowAsync<IOException>(f)));
    }

    // And it was never waiting for the socket, so letting it go leaves no more room to queue than there was.
    [Fact]
    public async Task WhatItsOpenerGaveUpAfterItWasWritten_LeavesNoMoreRoomToQueue()
    {
        await using var server = await OpenedAsync();
        var tunnel = _relay.Registry.Find(_household, ServerName)!;
        var given = await tunnel.OpenStreamAsync("mcp", CancellationToken.None);
        var other = await tunnel.OpenStreamAsync("mcp", CancellationToken.None);
        await given.WriteAsync(new byte[1024 * 1024]);
        await SettledAsync(tunnel);
        await PausedAsync(server, tunnel);
        await given.DisposeAsync();

        var writing = other.WriteAsync(new byte[512 * 1024]).AsTask();
        await Eventually.Settle();

        writing.IsCompleted.ShouldBeFalse();
        await other.DisposeAsync();
        await Should.ThrowAsync<IOException>(writing.WaitAsync(_promptly));
    }

    // Everything that can be sent has been.
    private static async Task SettledAsync(OpenTunnel tunnel)
    {
        int before;
        do
        {
            before = tunnel.Outstanding;
            await Eventually.Settle();
        }
        while (tunnel.Outstanding != before);
    }

    // Whoever did not open a stream is the one that answers on it, and may end it as soon as it has: here
    // the relay's own gateway, asked to close its connection after its answer. Its answer still arrives.
    [Fact]
    public async Task AnAnswerWhoseConnectionWasClosedAfterIt_StillArrivesWhole()
    {
        await using var first = await OpenedAsync();
        var tunnel = _relay.Registry.Find(_household, ServerName)!;
        await first.SendAsync(Open, 2, Encoding.UTF8.GetBytes(BackCallProtocol.Metrics));
        await first.SendAsync(Data, 2, Encoding.ASCII.GetBytes(
            "POST /nowhere HTTP/1.1\r\nHost: x\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"));
        var answer = await AnswerAsync(first);
        answer.ShouldStartWith("HTTP/1.1 403");
        await PausedAsync(first, tunnel);

        await using var second = await ResumedAsync(first.Id, received: 0, attempt: 1);
        (await second.ControlAsync()).ShouldNotBeNull()["type"]!.GetValue<string>().ShouldBe("resumed");

        (await AnswerAsync(second)).ShouldBe(answer);
    }

    // What comes on the one stream there is, until it ends.
    private static async Task<string> AnswerAsync(TunnelPeer server)
    {
        var answer = new StringBuilder();
        var frame = await server.FrameAsync();
        for (; frame.Frame is Data or Credit; frame = await server.FrameAsync())
        {
            answer.Append(frame.Frame == Data ? Encoding.UTF8.GetString(frame.Payload) : "");
        }

        frame.Frame.ShouldBe(Close);
        return answer.ToString();
    }

    private static async Task PausedAsync(TunnelPeer server, OpenTunnel tunnel)
    {
        await server.DisposeAsync();
        await Eventually.Until(() => tunnel.IsPaused, "the relay notices");
    }

    private static byte[] Count(long count)
    {
        var bytes = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(bytes, count);
        return bytes;
    }

    // The relay's answer can be lost with the connection it was on. Only what the server says it has had
    // lets go of anything, so it asks again and is answered the same.
    [Fact]
    public async Task AResumeWhoseAnswerWasLost_CanBeAskedAgain()
    {
        await using var first = await OpenedAsync();
        await using var stream = await _relay.Registry.Find(_household, ServerName)!.OpenStreamAsync("mcp", CancellationToken.None);
        await stream.WriteAsync("kept"u8.ToArray());
        await first.FrameAsync();
        await first.DisposeAsync();

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await using var again = await ResumedAsync(first.Id, received: 1, attempt);
            (await again.ControlAsync()).ShouldNotBeNull()["type"]!.GetValue<string>().ShouldBe("resumed");
            Encoding.UTF8.GetString((await again.FrameAsync()).Payload).ShouldBe("kept", $"attempt {attempt}");
        }
    }

    // An attempt that was slow to arrive must not take the tunnel back from the one made after it, whose
    // connection is the live one.
    [Fact]
    public async Task AnAttemptOvertakenByALaterOne_ChangesNothing()
    {
        await using var first = await OpenedAsync();
        var tunnel = _relay.Registry.Find(_household, ServerName)!;
        await first.DisposeAsync();
        await using var later = await ResumedAsync(first.Id, received: 0, attempt: 2);
        (await later.ControlAsync()).ShouldNotBeNull()["type"]!.GetValue<string>().ShouldBe("resumed");

        await using var earlier = await ResumedAsync(first.Id, received: 0, attempt: 1);

        (await earlier.ClosedAsync()).ShouldBe(TunnelProtocol.NotResumed);
        await using var stream = await tunnel.OpenStreamAsync("mcp", CancellationToken.None);
        (await later.FrameAsync()).Frame.ShouldBe(Open);
        _relay.Registry.Find(_household, ServerName).ShouldBeSameAs(tunnel);
    }

    // The relay may not know that the connection it has is dead, and may still be reading from it when
    // the server comes back. What it says it has had must be all that it will ever handle from it.
    [Fact]
    public async Task AServerBackBeforeTheRelayNoticed_HasNothingItSentLostOrHandledTwice()
    {
        var current = await OpenedAsync();
        var id = current.Id;
        var tunnel = _relay.Registry.Find(_household, ServerName)!;
        await using var stream = await tunnel.OpenStreamAsync("mcp", CancellationToken.None);
        var (_, streamId, _) = await current.FrameAsync();
        var heard = new MemoryStream();
        var hearing = Task.Run(async () =>
        {
            var buffer = new byte[4096];
            while (heard.Length < 4 * 2000)
            {
                heard.Write(buffer, 0, await stream.ReadAsync(buffer));
            }
        });

        var sent = new List<byte[]>();
        for (var round = 1; round <= 20; round++)
        {
            // Sent and left on its way: the connection is not ended, only left behind.
            for (var i = 0; i < 100; i++)
            {
                var word = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(word, sent.Count);
                sent.Add(word);
                await current.SendAsync(Data, streamId, word);
            }

            var left = current;
            current = await ResumedAsync(id, received: 1, attempt: round);
            var had = (await current.ControlAsync()).ShouldNotBeNull()["received"]!.GetValue<int>();
            foreach (var word in sent.Skip(had).ToList())
            {
                await current.SendAsync(Data, streamId, word);
            }

            await left.DisposeAsync();
        }

        await hearing.WaitAsync(_promptly);
        heard.ToArray().Chunk(4).Select(w => BinaryPrimitives.ReadInt32BigEndian(w)).ShouldBe(Enumerable.Range(0, 2000));
        await current.DisposeAsync();
    }

    // The same rule with the moment held still: a message being handled as the server comes back is
    // handled, and counted, before the relay says what it has had. Said a moment sooner, the server
    // would send it again, and it would be handled twice.
    [Fact]
    public async Task AMessageBeingHandledWhenTheServerComesBack_IsCountedBeforeTheAnswer()
    {
        var handling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var mux = new TunnelMux(
            TunnelEnd.Relay, new ResumeGrant("an id", TimeSpan.FromMinutes(1)),
            async (_, _) =>
            {
                handling.TrySetResult();
                await handled.Task;
            });
        var (first, firstPeer) = await SocketsAsync();
        var running = mux.RunAsync(new TunnelSocket(first), null, CancellationToken.None);
        await using var server = new TunnelPeer(firstPeer);
        await server.SendAsync("""{"type":"keys","keys":"{}"}""");
        await handling.Task.WaitAsync(_promptly);

        var (second, secondPeer) = await SocketsAsync();
        await using var back = new TunnelPeer(secondPeer);
        var resuming = mux.ResumeAsync(new TunnelSocket(second), received: 0, attempt: 1, answers: true, CancellationToken.None);
        await Eventually.Settle();
        resuming.IsCompleted.ShouldBeFalse("the message is still being handled");

        handled.SetResult();
        (await resuming.WaitAsync(_promptly)).ShouldBeOfType<Resumption.CarriedOn>();
        (await back.ControlAsync()).ShouldNotBeNull().ToJsonString().ShouldBe("""{"type":"resumed","received":1}""");
        await running.WaitAsync(_promptly);
    }

    // A timer that has just come due may still run after the tunnel was carried on and the timer let go.
    [Fact]
    public async Task AWaitThatRunsOutJustAfterTheTunnelWasCarriedOn_ClosesNothing()
    {
        var clock = new LateTimers();
        await using var mux = new TunnelMux(
            TunnelEnd.Relay, new ResumeGrant("an id", TimeSpan.FromMinutes(1)), (_, _) => Task.CompletedTask, clock: clock);
        var (first, firstPeer) = await SocketsAsync();
        var running = mux.RunAsync(new TunnelSocket(first), null, CancellationToken.None);
        firstPeer.Abort();
        await running.WaitAsync(_promptly);
        mux.IsPaused.ShouldBeTrue();
        var (second, secondPeer) = await SocketsAsync();
        await using var back = new TunnelPeer(secondPeer);
        (await mux.ResumeAsync(new TunnelSocket(second), received: 0, attempt: 1, answers: true, CancellationToken.None))
            .ShouldBeOfType<Resumption.CarriedOn>();

        clock.RunOut();

        mux.IsClosed.ShouldBeFalse();
        await using var stream = await mux.OpenAsync("mcp", CancellationToken.None);
        (await back.ControlAsync()).ShouldNotBeNull()["type"]!.GetValue<string>().ShouldBe("resumed");
        (await back.FrameAsync()).Frame.ShouldBe(Open);
    }

    // The relay may answer a server that asks to carry its tunnel on with a new one: it has restarted,
    // say. Both tunnels number their streams alike, so every one of the old has ended by the time the
    // first of the new is read.
    [Fact]
    public async Task AServerGivenANewTunnelInstead_EndsEveryStreamOfTheOldOne()
    {
        await using var echo = new EchoListener();
        await using var hub = await TunnelHub.StartAsync();
        await using var server = await StartAsync(hub, echo);
        var first = await hub.AcceptAsync();
        await first.SendAsync(Admitted(resume: new string('a', 64)));
        await first.SendAsync(Open, 1, Encoding.UTF8.GetBytes(EchoTag));
        await first.SendAsync(Data, 1, "old"u8.ToArray());
        Encoding.UTF8.GetString((await first.FrameAsync()).Payload).ShouldBe("old");
        await first.DisposeAsync();

        await using var second = await hub.AcceptAsync();
        (await second.ControlAsync()).ShouldNotBeNull()["type"]!.GetValue<string>().ShouldBe("resume");
        echo.Open.ShouldBe(1, "it is kept for as long as it may be carried on");
        await second.SendAsync(Admitted(resume: new string('b', 64)));
        await second.SendAsync(Open, 1, Encoding.UTF8.GetBytes(EchoTag));
        await second.SendAsync(Data, 1, "new"u8.ToArray());

        Encoding.UTF8.GetString((await second.FrameAsync()).Payload).ShouldBe("new");
        await Eventually.Until(() => echo.Open == 1, "only the new tunnel's stream is open");
    }

    // Two ends of one WebSocket, over loopback.
    private static async Task<(WebSocket Relay, WebSocket Server)> SocketsAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = new TcpClient();
        var accepting = listener.AcceptTcpClientAsync();
        await server.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        return (
            WebSocket.CreateFromStream((await accepting).GetStream(), new WebSocketCreationOptions { IsServer = true }),
            WebSocket.CreateFromStream(server.GetStream(), new WebSocketCreationOptions { IsServer = false }));
    }

    // A clock whose timers come due only when they are told to, whether or not they have been let go by
    // then, as one already on its way to its callback does.
    private sealed class LateTimers : TimeProvider
    {
        private readonly ConcurrentQueue<Action> _due = new();

        public void RunOut()
        {
            _due.ShouldNotBeEmpty();
            while (_due.TryDequeue(out var due))
            {
                due();
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _due.Enqueue(() => callback(state));
            return new Timer();
        }

        private sealed class Timer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    public static TheoryData<string, string?> NotAResume => new()
    {
        { "nothing that reads", "no json" },
        { "another message", """{"type":"keys","keys":"{}"}""" },
        { "nothing at all", null }
    };

    [Theory]
    [MemberData(nameof(NotAResume))]
    public async Task AConnectionThatSaysItResumesAndDoesNot_IsClosed_AndTouchesNoTunnel(string how, string? says)
    {
        var clock = new ArmedClock();
        await using var relay = await StartRelayAsync(clock: clock);
        await using var first = await OpenedAsync(relay);
        var tunnel = relay.Registry.Find(_household, ServerName)!;

        await using var asking = await TunnelPeer.DialAsync(relay, _credential, ServerName, offers: "2", resumes: true);
        if (says is null)
        {
            await clock.AdvancePastAsync(TimeSpan.FromSeconds(10));
        }
        else
        {
            await asking.SendAsync(says);
        }

        (await asking.ClosedAsync()).ShouldBe(says is null ? null : TunnelProtocol.NotResumed, how);
        relay.Registry.Find(_household, ServerName).ShouldBeSameAs(tunnel);
        await using var stream = await tunnel.OpenStreamAsync("mcp", CancellationToken.None);
        (await first.FrameAsync()).Frame.ShouldBe(Open, "the tunnel there was still has its connection");
    }

    // A proxy that reloads may close what it carries, cleanly and with the very status a restarting
    // relay uses. Only a reason an end gives on purpose ends a tunnel.
    [Theory]
    [InlineData(WebSocketCloseStatus.NormalClosure, "")]
    [InlineData(WebSocketCloseStatus.EndpointUnavailable, "")]
    [InlineData(WebSocketCloseStatus.EndpointUnavailable, "going away")]
    [InlineData(WebSocketCloseStatus.PolicyViolation, "")]
    public async Task AConnectionClosedWithNoReasonOfOurs_LeavesItsTunnelToBeCarriedOn(
        WebSocketCloseStatus status, string description)
    {
        await using var first = await OpenedAsync();
        var tunnel = _relay.Registry.Find(_household, ServerName)!;

        await first.CloseAsync(status, description);

        await Eventually.Until(() => tunnel.IsPaused, "the relay keeps the tunnel");
        await using var second = await ResumedAsync(first.Id, received: 0, attempt: 1);
        (await second.ControlAsync()).ShouldNotBeNull()["type"]!.GetValue<string>().ShouldBe("resumed");
        tunnel.IsPaused.ShouldBeFalse();
    }

    [Fact]
    public async Task AServerWhoseConnectionIsClosedWithNoReasonOfOurs_CarriesItsTunnelOn()
    {
        await using var echo = new EchoListener();
        await using var hub = await TunnelHub.StartAsync();
        await using var server = await StartAsync(hub, echo);
        await using var first = await hub.AcceptAsync();
        await first.SendAsync(Admitted(resume: new string('a', 64)));
        await first.SendAsync(Open, 1, Encoding.UTF8.GetBytes(EchoTag));
        await first.SendAsync(Data, 1, "one"u8.ToArray());
        Encoding.UTF8.GetString((await first.FrameAsync()).Payload).ShouldBe("one");

        await first.CloseAsync(WebSocketCloseStatus.EndpointUnavailable, "");

        await using var second = await hub.AcceptAsync();
        second.Resumes.ShouldBe("1");
        var asked = (await second.ControlAsync()).ShouldNotBeNull();
        asked["type"]!.GetValue<string>().ShouldBe("resume");
        asked["id"]!.GetValue<string>().ShouldBe(new string('a', 64));
        asked["received"]!.GetValue<int>().ShouldBe(2, "the open and what was sent on it");
        await second.SendAsync("""{"type":"resumed","received":1}""");
        await second.SendAsync(Data, 1, "two"u8.ToArray());
        Encoding.UTF8.GetString((await second.FrameAsync()).Payload).ShouldBe("two", "the same stream goes on");
    }

    // What never waits for room is bounded all the same: a peer that has stopped acknowledging is not
    // kept messages for without end.
    [Fact]
    public async Task APeerThatAcknowledgesNothing_IsKeptOnlySoMuchFor()
    {
        // Each is refused with a reset, which never waits. Read, so nothing but the missing acks is wrong.
        // The mux alone, not a relay: its gateway would log and report every one of the thousands.
        var reason = new string('x', 2000);
        await using var mux = new TunnelMux(
            TunnelEnd.Relay, new ResumeGrant("an id", TimeSpan.FromMinutes(1)), (_, _) => Task.CompletedTask,
            (stream, _) =>
            {
                stream.Reset(reason);
                return Task.CompletedTask;
            });
        var (relay, peer) = await SocketsAsync();
        var running = mux.RunAsync(new TunnelSocket(relay), null, CancellationToken.None);
        await using var server = new TunnelPeer(peer);
        var opened = 0;
        for (; opened < 6000 && !server.HasEnded; opened++)
        {
            await server.SendAsync(Open, (uint)(2 * opened + 2), "refused"u8.ToArray());
        }

        (await server.ClosedAsync()).ShouldBe(TunnelProtocol.Violated);
        await running.WaitAsync(_promptly);
        opened.ShouldBeGreaterThan(4000, "8 MiB of resets is kept before it is too much");
    }

    // A protocol 1 tunnel's reader is stopped by a full stream, and answers no ping until it is read.
    // Nothing would carry such a tunnel on, so it keeps the older, longer timings.
    [Fact]
    public async Task AnOlderTunnelWithAStreamNobodyReads_IsNotGivenUpOnAnySooner()
    {
        await using var echo = new EchoListener();
        await using var relay = await StartRelayAsync(new TunnelSettings
        {
            ResumableKeepAlive = TimeSpan.FromMilliseconds(100),
            ResumableKeepAliveTimeout = TimeSpan.FromMilliseconds(100)
        });
        await using var server = await TunnelledServer.StartAsync(
            relay.Hub, _credential, ServerName,
            elsewhere: new Dictionary<string, int> { [EchoTag] = echo.Port },
            tunnel: settings => settings with { Protocol = TunnelProtocol.Plain });
        await Eventually.Until(() => relay.Registry.Find(_household, ServerName) is not null, "the tunnel opens");
        var tunnel = relay.Registry.Find(_household, ServerName)!;
        await using var unread = await tunnel.OpenStreamAsync(EchoTag, CancellationToken.None);
        using var enough = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        // Far more than every buffer between the two holds, and none of what comes back is read.
        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            while (true)
            {
                await unread.WriteAsync(new byte[256 * 1024], enough.Token);
            }
        });

        tunnel.IsOpen.ShouldBeTrue("ten times the newer timings have passed with no ping answered");
    }

    private Task<RelayHost> StartRelayAsync(TunnelSettings? tunnel = null, TimeProvider? clock = null) =>
        RelayHost.StartAsync(
            _accounts, AgentCredential, redis.ConnectionString,
            SigningKeyStore.Open(new SigningKeySettings { KeyDirectory = _keyDirectory }), new RecordingMetricsPublisher(),
            tunnel: tunnel, clock: clock);

    // A server on protocol 2 that the test plays.
    private async Task<TunnelPeer> OpenedAsync(RelayHost? on = null)
    {
        var relay = on ?? _relay;
        var server = await TunnelPeer.DialAsync(relay, _credential, ServerName, offers: "2");
        var resume = (await server.ControlAsync()).ShouldNotBeNull()["resume"].ShouldNotBeNull();
        server.Id = resume["id"]!.GetValue<string>();
        server.Id.Length.ShouldBe(64, "256 bits");
        resume["wait"]!.GetValue<string>().ShouldBe("00:01:00");
        await Eventually.Until(() => relay.Registry.Find(_household, ServerName) is not null, "the tunnel opens");
        return server;
    }

    // The same server on another connection, asking to carry its tunnel on.
    private async Task<TunnelPeer> ResumedAsync(string id, long received, long attempt)
    {
        var server = await TunnelPeer.DialAsync(_relay, _credential, ServerName, offers: "2", resumes: true);
        await server.SendAsync(new JsonObject
        {
            ["type"] = "resume", ["id"] = id, ["received"] = received, ["attempt"] = attempt
        }.ToJsonString());
        return server;
    }

    private static async Task ReadAsync(TunnelStream stream, string expected)
    {
        var read = new byte[expected.Length];
        await stream.ReadExactlyAsync(read).AsTask().WaitAsync(_promptly);
        Encoding.UTF8.GetString(read).ShouldBe(expected);
    }

    // Far more than any window, read as it comes.
    private static async Task ReadMuchAsync(TunnelPeer peer, TunnelStream stream, uint id)
    {
        var chunk = new byte[32 * 1024];
        var buffer = new byte[chunk.Length];
        for (var i = 0; i < 4 * 64; i++)
        {
            await peer.SendAsync(Data, id, chunk);
            await stream.ReadExactlyAsync(buffer).AsTask().WaitAsync(_promptly);
        }
    }

    private static string Admitted(string? resume = null)
    {
        var admitted = new JsonObject
        {
            ["type"] = "admitted", ["tenantId"] = "casa", ["serverName"] = ServerName,
            ["audience"] = "vault.casa.tunnel", ["keys"] = """{"keys":[]}"""
        };
        if (resume is not null)
        {
            // Longer than any test waits, so nothing here ends because this did.
            admitted["resume"] = new JsonObject { ["id"] = resume, ["wait"] = "00:10:00" };
        }

        return admitted.ToJsonString();
    }

    private static Task<TunnelledServer> StartAsync(TunnelHub hub, EchoListener echo) =>
        TunnelledServer.StartAsync(
            hub.Address, "a credential", ServerName,
            elsewhere: new Dictionary<string, int> { [EchoTag] = echo.Port });

    private sealed class FrameComparer : IEqualityComparer<(byte Frame, uint Id, byte[] Payload)>
    {
        public bool Equals((byte Frame, uint Id, byte[] Payload) x, (byte Frame, uint Id, byte[] Payload) y) =>
            x.Frame == y.Frame && x.Id == y.Id && x.Payload.SequenceEqual(y.Payload);

        public int GetHashCode((byte Frame, uint Id, byte[] Payload) frame) => HashCode.Combine(frame.Frame, frame.Id);
    }
}