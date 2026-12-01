using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Domain.DTOs.Tunnel;
using Domain.Security;
using Mcp.Hosting.Tunnel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Tests.Integration.Fixtures;

using static Tests.Integration.Tunnels.TunnelFrames;

namespace Tests.Integration.Tunnels;

internal static class TunnelFrames
{
    public const byte Open = 1;
    public const byte Data = 2;
    public const byte Close = 3;
    public const byte Reset = 4;
    public const byte Ack = 5;
    public const byte Credit = 6;
}

// One end of a tunnel as bytes. What arrives is read all the time, so an ack is noted and passed
// over, and a close is answered, whatever the test is waiting for.
internal sealed class TunnelPeer : IAsyncDisposable
{
    private static readonly TimeSpan _promptly = TimeSpan.FromSeconds(15);

    private readonly WebSocket _socket;
    private readonly bool _showsAcks;
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly TaskCompletionSource? _done;
    private readonly Channel<(WebSocketMessageType Type, byte[] Bytes)> _arrived =
        Channel.CreateUnbounded<(WebSocketMessageType, byte[])>();
    private readonly Task _reading;
    private long _acknowledged;

    public TunnelPeer(
        WebSocket socket, string? offered = null, string? resumes = null, TaskCompletionSource? done = null,
        bool showsAcks = false)
    {
        _socket = socket;
        _showsAcks = showsAcks;
        Offered = offered;
        Resumes = resumes;
        _done = done;
        _reading = ReadAsync();
    }

    public string? Offered { get; }

    public string? Resumes { get; }

    // What its tunnel is carried on by.
    public string Id { get; set; } = "";

    public bool HasEnded => _reading.IsCompleted;

    public long Acknowledged => Interlocked.Read(ref _acknowledged);

    public static async Task<TunnelPeer> DialAsync(
        RelayHost relay, string credential, string serverName, string? offers, bool resumes = false)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", SharedSecret.Header(credential));
        socket.Options.SetRequestHeader(TunnelProtocol.ServerHeader, serverName);
        if (offers is not null)
        {
            socket.Options.SetRequestHeader(TunnelProtocol.ProtocolHeader, offers);
        }

        if (resumes)
        {
            socket.Options.SetRequestHeader(TunnelProtocol.ResumeHeader, "1");
        }

        await socket.ConnectAsync(new Uri(relay.Hub), CancellationToken.None);
        return new TunnelPeer(socket);
    }

    public Task SendAsync(string control) => SendAsync(WebSocketMessageType.Text, Encoding.UTF8.GetBytes(control));

    public async Task CloseAsync(WebSocketCloseStatus status, string description)
    {
        await _socket.CloseOutputAsync(status, description, CancellationToken.None);
        await _reading.WaitAsync(_promptly);
    }

    public async Task SendAsync(byte frame, uint id, byte[] payload)
    {
        var message = new byte[5 + payload.Length];
        message[0] = frame;
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(1), id);
        payload.CopyTo(message, 5);
        await SendAsync(WebSocketMessageType.Binary, message);
    }

    private async Task SendAsync(WebSocketMessageType type, byte[] message)
    {
        await _sending.WaitAsync();
        try
        {
            await _socket.SendAsync(message, type, true, CancellationToken.None);
        }
        catch (Exception ex) when (TunnelSocket.IsGone(ex))
        {
            // Closed on what was sent before this, which is what the test asks about.
        }
        finally
        {
            _sending.Release();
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
                    if (_socket.State is WebSocketState.CloseReceived)
                    {
                        await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
                    }

                    return;
                }

                var bytes = message.ToArray();
                if (result.MessageType == WebSocketMessageType.Binary && bytes[0] == Ack && !_showsAcks)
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
        try
        {
            _socket.Abort();
            await _reading;
            _socket.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // The request it came on ended first, and took the socket with it.
        }

        _done?.TrySetResult();
    }
}

// A hub that is only a WebSocket endpoint: what a server connects to, and the test answers.
internal sealed class TunnelHub : IAsyncDisposable
{
    private static readonly TimeSpan _promptly = TimeSpan.FromSeconds(15);

    private readonly Channel<TunnelPeer> _peers = Channel.CreateUnbounded<TunnelPeer>();
    private WebApplication _app = null!;
    private int _port;

    public string Address => $"ws://localhost:{_port}{TunnelProtocol.Path}";

    // `showsAcks` for a test that must see there are none, where they are otherwise passed over.
    public static async Task<TunnelHub> StartAsync(bool showsAcks = false)
    {
        var hub = new TunnelHub();
        (hub._port, hub._app) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
            var app = builder.Build();
            app.UseWebSockets();
            app.Map(TunnelProtocol.Path, async (HttpContext http) =>
            {
                hub.Requests.Enqueue($"{http.Request.Path}{http.Request.QueryString} "
                                     + string.Join('\n', http.Request.Headers.Select(h => $"{h.Key}: {h.Value}")));
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                hub._peers.Writer.TryWrite(new TunnelPeer(
                    await http.WebSockets.AcceptWebSocketAsync(),
                    http.Request.Headers[TunnelProtocol.ProtocolHeader].ToString(),
                    http.Request.Headers[TunnelProtocol.ResumeHeader].ToString(),
                    done,
                    showsAcks));
                await done.Task.WaitAsync(http.RequestAborted).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            });
            return app;
        });
        return hub;
    }

    // Every connection's path, query and headers.
    public ConcurrentQueue<string> Requests { get; } = new();

    public Task<TunnelPeer> AcceptAsync() => _peers.Reader.ReadAsync().AsTask().WaitAsync(_promptly);

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        TestPort.Release(_port);
    }
}