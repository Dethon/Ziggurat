using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Domain.DTOs.Tunnel;

namespace Mcp.Hosting.Tunnel;

// One whole WebSocket message. Its bytes are the socket's own buffer, good until the next is received.
public readonly record struct TunnelMessage(WebSocketMessageType Type, ReadOnlyMemory<byte> Bytes)
{
    // The control message this is, or null for a frame, or for one this end does not read: a newer peer
    // may say things it does not know.
    public TunnelControl? Control()
    {
        if (Type != WebSocketMessageType.Text)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<TunnelControl>(Bytes.Span, TunnelProtocol.SerializerOptions);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return null;
        }
    }
}

// One WebSocket of a tunnel, as whole messages. A tunnel may go through several, one after another, so
// nothing about its streams is known here.
public sealed class TunnelSocket(WebSocket socket)
{
    // Bigger than any frame either end writes and any key set the relay hands over; a peer sending
    // more is not speaking this protocol.
    private const int MaxMessage = 1024 * 1024;

    // How long the other end is given to answer a close before its socket is dropped.
    private static readonly TimeSpan _closeGrace = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly ArrayBufferWriter<byte> _buffer = new(64 * 1024);
    private string? _closing;

    // What a socket that went away throws, whichever way it went.
    public static bool IsGone(Exception ex) =>
        ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException
            or InvalidOperationException;

    // How the WebSocket was closed, once it has been: the status and the description the other end
    // gave, which is how a refused tunnel learns its reason.
    public WebSocketCloseStatus? CloseStatus => socket.CloseStatus;

    public string? CloseStatusDescription => socket.CloseStatusDescription;

    // Once this end has begun to close it nothing more is sent, and what is left is the answer.
    public bool IsClosing => Volatile.Read(ref _closing) is not null;

    // Why it was closed, as whichever end did it said: this end, unless all it did was answer. Null for
    // one that only went away.
    public string? Reason =>
        Volatile.Read(ref _closing) is { Length: > 0 } ours ? ours
        : CloseStatusDescription is { Length: > 0 } theirs ? theirs
        : null;

    public Task SendAsync(TunnelControl control, CancellationToken ct) =>
        SendAsync(
            WebSocketMessageType.Text,
            JsonSerializer.SerializeToUtf8Bytes(control, TunnelProtocol.SerializerOptions),
            ct);

    public async Task SendAsync(WebSocketMessageType type, ReadOnlyMemory<byte> message, CancellationToken ct)
    {
        await _sending.WaitAsync(ct);
        try
        {
            await socket.SendAsync(message, type, true, ct);
        }
        finally
        {
            _sending.Release();
        }
    }

    // Null once the other end closed it, or sent a message over the limit. Throws when it went away
    // (IsGone). One that was cut partway through a message never gives that message.
    public async Task<TunnelMessage?> ReceiveAsync(CancellationToken ct)
    {
        _buffer.ResetWrittenCount();
        while (true)
        {
            var result = await socket.ReceiveAsync(_buffer.GetMemory(16 * 1024), ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                // Answered, so the other end's close completes rather than waiting out its timeout.
                await CloseAsync(WebSocketCloseStatus.NormalClosure, "");
                return null;
            }

            _buffer.Advance(result.Count);
            if (_buffer.WrittenCount > MaxMessage)
            {
                await CloseAsync(WebSocketCloseStatus.MessageTooBig, TunnelProtocol.Violated);
                return null;
            }

            if (result.EndOfMessage)
            {
                return new TunnelMessage(result.MessageType, _buffer.WrittenMemory);
            }
        }
    }

    // Says why and lets the other end close its side; the reader then ends. Best effort and bounded: a
    // socket that is already gone has nobody left to tell, and one that never answers is dropped.
    public async Task CloseAsync(WebSocketCloseStatus status, string reason)
    {
        if (Interlocked.CompareExchange(ref _closing, reason, null) is not null)
        {
            return;
        }

        using var grace = new CancellationTokenSource(_closeGrace);
        try
        {
            await _sending.WaitAsync(grace.Token);
            try
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    await socket.CloseOutputAsync(status, reason, grace.Token);
                }
            }
            finally
            {
                _sending.Release();
            }

            _ = AbortUnansweredAsync();
        }
        catch (Exception ex) when (IsGone(ex))
        {
            Abort();
        }
    }

    // Never thrown out of: the framework's abort disposes the connection's stream, and a reader that finds
    // the connection gone in the same moment clears what that dispose is about to use, which then throws a
    // NullReferenceException. The connection is gone either way, and whoever aborts a socket is ending a
    // tunnel that has to end: out of the tunnel's writer it ended the tunnel client's service instead.
    public void Abort()
    {
        try
        {
            socket.Abort();
        }
        catch (NullReferenceException)
        {
        }
    }

    // Closed with a reason before any stream was carried, and read until the other end has answered.
    public async Task RefuseAsync(WebSocketCloseStatus status, string reason)
    {
        await CloseAsync(status, reason);
        try
        {
            while (await ReceiveAsync(CancellationToken.None) is not null)
            {
            }
        }
        catch (Exception ex) when (IsGone(ex))
        {
        }
    }

    private async Task AbortUnansweredAsync()
    {
        await Task.Delay(_closeGrace);
        if (socket.State is not (WebSocketState.Closed or WebSocketState.Aborted))
        {
            Abort();
        }
    }
}