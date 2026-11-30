using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Domain.DTOs.Tunnel;

namespace Mcp.Hosting.Tunnel;

// Which end of a tunnel this is. The relay numbers the streams it opens odd and the server even, so
// the two never pick the same number.
public enum TunnelEnd
{
    Relay,
    Server
}

// One tunnel's WebSocket carrying numbered streams of bytes in both directions, and nothing more.
// Either end opens a stream with a tag saying what it is for; what travels inside is whatever the
// two ends put there (HTTP/1.1 for every stream today), so nothing here knows about MCP, pages or
// WebSocket upgrades — and nothing about them needs to change to travel through it.
//
// Binary messages are streams' frames: one byte saying what the frame is, the stream's number
// (four bytes, big-endian), then the payload — the tag for an open, bytes for data, nothing for a
// close, the reason for a reset. Text messages are control messages (Domain's TunnelControl), handed
// to the end that owns them in the order they arrived among the frames, so a key sent before a call
// is held before the call is read. What admits a tunnel comes before any of them and is not the mux's:
// by the time there is one, both ends know which protocol it speaks.
//
// Protocol 2 adds two frames. A credit (the stream's number, then four bytes) lets that stream send so
// much more: each has a window of its own (TunnelStream), so one nobody reads holds up only itself. An
// ack (number 0, then eight bytes) is how many messages have arrived (TunnelCarrier).
//
// On protocol 2 the reader never waits: not for a stream's reader, and not for a send, since what it
// has to say is posted to the one writer. An end whose reader can wait stops hearing the very acks and
// credits the other end is waiting on, and two such ends wait for each other for good. On protocol 1 a
// stream nobody reads does stop the reader, as it always did.
//
// A close from either end ends the stream in both directions: an HTTP/1.1 exchange never half-closes
// and neither does a WebSocket upgraded inside one. A reset ends it with a reason, which the other
// end's next read throws.
public sealed class TunnelMux : IAsyncDisposable
{
    private const int HeaderLength = 5;
    private const int MaxDataPayload = 32 * 1024;

    private readonly Func<TunnelControl, CancellationToken, Task> _control;
    private readonly Func<TunnelStream, string, Task>? _accept;
    private readonly TunnelCarrier _carrier;
    private readonly ConcurrentDictionary<uint, TunnelStream> _streams = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly uint _parity;
    private readonly bool _resumable;
    private TunnelSocket? _socket;
    private uint _lastOpened;

    // `protocol` is what both ends agreed on (TunnelProtocol). `accept` is handed every stream the other
    // end opens, with its tag, and owns it from then on; without one, every such stream is reset.
    public TunnelMux(
        TunnelEnd end,
        int protocol,
        Func<TunnelControl, CancellationToken, Task> control,
        Func<TunnelStream, string, Task>? accept = null)
    {
        _control = control;
        _accept = accept;
        _resumable = protocol >= TunnelProtocol.Resumable;
        _carrier = new TunnelCarrier(_resumable, Violated);
        _parity = end == TunnelEnd.Relay ? 1u : 0u;
        _lastOpened = _parity == 1 ? uint.MaxValue : 0u;
    }

    public bool IsClosed => _closed.IsCancellationRequested;

    // Cancelled when the tunnel closes, for whatever reason.
    public CancellationToken Closed => _closed.Token;

    // Carries the tunnel over this socket until the socket closes or fails, then resets every stream
    // still open. Returns normally either way: a dropped tunnel is the ordinary end of one.
    public async Task RunAsync(TunnelSocket socket, CancellationToken ct)
    {
        Volatile.Write(ref _socket, socket);
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var writing = WriteAsync(socket, ending.Token);
        try
        {
            while (await socket.ReceiveAsync(ct) is { } message)
            {
                await HandleAsync(message, ct);
            }
        }
        catch (Exception ex) when (TunnelSocket.IsGone(ex))
        {
        }
        finally
        {
            await ending.CancelAsync();
            await writing;
            Shut();
        }
    }

    public async Task<TunnelStream> OpenAsync(string tag, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);
        var id = Interlocked.Add(ref _lastOpened, 2);
        var stream = new TunnelStream(this, id, _resumable);
        _streams[id] = stream;
        try
        {
            await _carrier.SendAsync(FrameOf(Frame.Open, id, Encoding.UTF8.GetBytes(tag)), () => true, ct);
        }
        catch
        {
            _streams.TryRemove(id, out _);
            throw;
        }

        // Closed between the two: whoever ended every stream may not have seen this one.
        if (IsClosed)
        {
            stream.EndedByPeer("the tunnel closed");
        }

        return stream;
    }

    // Goes before any frame sent after it, and waits for nothing: a key has to arrive ahead of the call
    // signed with it.
    public void SendControl(TunnelControl control) =>
        _carrier.Post(new TunnelCarrier.Message(
            WebSocketMessageType.Text,
            JsonSerializer.SerializeToUtf8Bytes(control, TunnelProtocol.SerializerOptions)));

    // Says why and lets the other end close its side; the reader then ends.
    public Task CloseAsync(WebSocketCloseStatus status, string reason) =>
        Volatile.Read(ref _socket) is { } socket ? socket.CloseAsync(status, reason) : Task.CompletedTask;

    public ValueTask DisposeAsync()
    {
        Volatile.Read(ref _socket)?.Abort();
        Shut();
        return ValueTask.CompletedTask;
    }

    internal static TunnelCarrier.Message AckOf(long received)
    {
        var count = new byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(count, received);
        return FrameOf(Frame.Ack, 0, count);
    }

    // Sent as far as the stream's window lets it, a frame at a time, each once there is room for it.
    internal async Task SendDataAsync(TunnelStream stream, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        while (!data.IsEmpty)
        {
            var taken = await stream.TakeWindowAsync(Math.Min(data.Length, MaxDataPayload), ct);
            bool sent;
            try
            {
                sent = await _carrier.SendAsync(
                    FrameOf(Frame.Data, stream.Id, data.Span[..taken]), () => !stream.IsEnded, ct);
            }
            catch
            {
                stream.GiveBackWindow(taken);
                throw;
            }

            if (!sent)
            {
                throw new IOException("the stream was closed");
            }

            data = data[taken..];
        }
    }

    // So much more of a stream has been read, and so much more of it may be sent.
    internal void SendCredit(uint id, int read)
    {
        if (!_streams.ContainsKey(id))
        {
            return;
        }

        var credit = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(credit, read);
        _carrier.Post(FrameOf(Frame.Credit, id, credit));
    }

    // The local end is done with a stream: the other end is told unless it said so first.
    internal void Forget(uint id)
    {
        if (_streams.TryRemove(id, out _))
        {
            _carrier.Post(FrameOf(Frame.Close, id, []));
        }

        _carrier.Reconsider();
    }

    internal void SendReset(uint id, string reason)
    {
        _streams.TryRemove(id, out _);
        _carrier.Post(FrameOf(Frame.Reset, id, Encoding.UTF8.GetBytes(reason)));
        _carrier.Reconsider();
    }

    private static TunnelCarrier.Message FrameOf(Frame frame, uint id, ReadOnlySpan<byte> payload)
    {
        var message = new byte[HeaderLength + payload.Length];
        message[0] = (byte)frame;
        BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(1), id);
        payload.CopyTo(message.AsSpan(HeaderLength));
        return new TunnelCarrier.Message(WebSocketMessageType.Binary, message);
    }

    // A socket that can no longer be written to is one to stop reading too, unless this end is the one
    // closing it: then the reader is what is left, for the other end's answer.
    private async Task WriteAsync(TunnelSocket socket, CancellationToken ct)
    {
        try
        {
            await _carrier.WriteAsync(socket, ct);
        }
        catch (Exception ex) when (TunnelSocket.IsGone(ex))
        {
            if (!socket.IsClosing && !ct.IsCancellationRequested)
            {
                socket.Abort();
            }
        }
    }

    private async Task HandleAsync(TunnelMessage message, CancellationToken ct)
    {
        var bytes = message.Bytes;
        if (message.Type == WebSocketMessageType.Text)
        {
            if (message.Control() is { } control)
            {
                await _control(control, ct);
            }
        }
        else if (_resumable && bytes.Length >= HeaderLength && (Frame)bytes.Span[0] is Frame.Ack)
        {
            // About the messages, so not one of them.
            if (!_carrier.Acknowledged(bytes.Span[HeaderLength..]))
            {
                Violated();
            }

            return;
        }
        else
        {
            await DispatchAsync(bytes, ct);
        }

        _carrier.Received(bytes.Length);
    }

    private async Task DispatchAsync(ReadOnlyMemory<byte> message, CancellationToken ct)
    {
        if (message.Length < HeaderLength)
        {
            return;
        }

        var frame = (Frame)message.Span[0];
        var id = BinaryPrimitives.ReadUInt32BigEndian(message.Span[1..]);
        var payload = message[HeaderLength..];
        switch (frame)
        {
            case Frame.Open:
                Accept(id, Encoding.UTF8.GetString(payload.Span));
                break;
            // Copied: the socket reads every message into one buffer it reuses.
            case Frame.Data when _streams.TryGetValue(id, out var stream):
                if (!_resumable)
                {
                    await stream.ReceiveAsync(payload.ToArray(), ct);
                }
                else if (!stream.TryReceive(payload.ToArray()))
                {
                    Violated();
                }

                break;
            // A stream that has just ended here may still be credited by an end that has not heard:
            // only what no end ever sends is a violation.
            case Frame.Credit when _resumable:
                if (!Credit(id, payload.Span))
                {
                    Violated();
                }

                break;
            case Frame.Close when _streams.TryRemove(id, out var stream):
                stream.EndedByPeer(null);
                _carrier.Reconsider();
                break;
            case Frame.Reset when _streams.TryRemove(id, out var stream):
                stream.EndedByPeer(Encoding.UTF8.GetString(payload.Span));
                _carrier.Reconsider();
                break;
        }
    }

    private bool Credit(uint id, ReadOnlySpan<byte> payload) =>
        payload.Length == sizeof(int)
        && BinaryPrimitives.ReadInt32BigEndian(payload) is > 0 and var read
        && (!_streams.TryGetValue(id, out var stream) || stream.TryCredit(read));

    // A stream the other end opened: numbered with the other end's parity, never one already open,
    // and handed to whoever accepts this end's streams — or refused.
    private void Accept(uint id, string tag)
    {
        if (_accept is null || id % 2 == _parity || _streams.ContainsKey(id))
        {
            SendReset(id, $"nothing here takes a '{tag}' stream");
            return;
        }

        var stream = new TunnelStream(this, id, _resumable);
        _streams[id] = stream;
        _ = AcceptAsync(stream, tag);
    }

    // Off the reader: whoever takes the stream may do anything before it first waits.
    private async Task AcceptAsync(TunnelStream stream, string tag)
    {
        await Task.Yield();
        try
        {
            await _accept!(stream, tag);
        }
        catch (Exception ex)
        {
            stream.Reset(ex.Message);
        }
    }

    // The other end did something the protocol never does, so nothing it says can be relied on.
    private void Violated() => _ = CloseAsync(WebSocketCloseStatus.ProtocolError, TunnelProtocol.Violated);

    private void Shut()
    {
        if (_closed.IsCancellationRequested)
        {
            return;
        }

        _closed.Cancel();
        _carrier.End();
        foreach (var id in _streams.Keys)
        {
            if (_streams.TryRemove(id, out var stream))
            {
                stream.EndedByPeer("the tunnel closed");
            }
        }
    }

    internal enum Frame : byte
    {
        Open = 1,
        Data = 2,
        Close = 3,
        Reset = 4,
        Ack = 5,
        Credit = 6
    }
}