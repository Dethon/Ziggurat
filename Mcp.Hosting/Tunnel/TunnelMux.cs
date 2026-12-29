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

// What became of carrying a tunnel on over another socket.
public abstract record Resumption
{
    // It goes on: how long it was paused, how many messages had to be sent again or for the first time,
    // and the run over the new socket, which completes when that socket ends.
    public sealed record CarriedOn(TimeSpan Paused, int Sent, Task Running) : Resumption;

    // A later attempt has it. This one's socket is of no use, and the tunnel is as it was.
    public sealed record Overtaken : Resumption;

    // It closed, or the other end says it has had something it cannot have.
    public sealed record Impossible : Resumption;
}

// One tunnel carrying numbered streams of bytes in both directions, and nothing more: over one
// WebSocket, or, where it can be carried on, over one after another.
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
// A protocol 2 tunnel outlives its socket. One that drops leaves it **paused**: every stream stays as it
// is and what is written waits. Another socket carries it on, each end sending what the other says it
// has not had, so a stream sees only a wait. It closes when an end says so, or when nobody carried it on
// in time. A protocol 1 tunnel closes with its socket.
//
// A close from either end ends the stream in both directions: an HTTP/1.1 exchange never half-closes
// and neither does a WebSocket upgraded inside one. A reset ends it with a reason, which the other
// end's next read throws.
public sealed class TunnelMux : IAsyncDisposable
{
    private const int HeaderLength = 5;
    private const int MaxDataPayload = 32 * 1024;

    // How much of an open's tag is read. The other end writes it, up to the largest message there is, and
    // refusing one quotes it in a log, on the errors feed and in the reset. Every tag anything takes is
    // shorter, so one that is cut is still none of them.
    private const int MaxTag = 64;

    private readonly Func<TunnelControl, CancellationToken, Task> _control;
    private readonly Func<TunnelStream, string, Task>? _accept;
    private readonly TunnelCarrier _carrier;
    private readonly ConcurrentDictionary<uint, TunnelStream> _streams = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly uint _parity;
    private readonly bool _resumable;
    private readonly TimeSpan _wait;
    private readonly TimeProvider _clock;
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private uint _lastOpened;

    // One attempt to carry it on at a time, each once the socket before it has ended.
    private readonly SemaphoreSlim _resuming = new(1, 1);
    private long _attempt;
    private Task _running = Task.CompletedTask;

    // What the tunnel is at, all of it under the gate: its socket while it is connected; the pause it
    // is in, which is whatever the timer that ends it was made for; and whether an end has said it is over.
    private readonly Lock _gate = new();
    private TunnelSocket? _socket;
    private Pause? _pause;
    private bool _ending;
    private bool _over;
    private string? _reason;

    // An end that has said it is over is never carried on, though its socket may still be closing. One
    // with no socket is over in the same step (OverNow): between the two it could still be carried on.

    private long _resumes;

    // Any change to whether it is connected.
    private readonly Pulse _changed = new();

    // Under the gate. One whose first socket has not begun has not dropped, and is no paused one: the
    // relay registers a tunnel just before it begins (TunnelRelay).
    private bool Connected => _pause is null && !_ending;

    private sealed class Pause(long since)
    {
        public long Since => since;

        public ITimer? Timer { get; set; }
    }

    // `resume` is how the two ends agreed to carry it on, or null for a protocol 1 tunnel. `accept` is
    // handed every stream the other end opens, with its tag, and owns it from then on; without one,
    // every such stream is reset. `clock` times the wait.
    public TunnelMux(
        TunnelEnd end,
        ResumeGrant? resume,
        Func<TunnelControl, CancellationToken, Task> control,
        Func<TunnelStream, string, Task>? accept = null,
        TimeProvider? clock = null)
    {
        _control = control;
        _accept = accept;
        _resumable = resume is not null;
        _wait = resume?.Wait ?? TimeSpan.Zero;
        _clock = clock ?? TimeProvider.System;
        _carrier = new TunnelCarrier(_resumable, Violated);
        _parity = end == TunnelEnd.Relay ? 1u : 0u;
        _lastOpened = _parity == 1 ? uint.MaxValue : 0u;
    }

    public bool IsClosed => _closed.IsCancellationRequested;

    // Cancelled when the tunnel closes, for whatever reason. A pause is not one.
    public CancellationToken Closed => _closed.Token;

    // Completes once it has closed and every stream has been ended.
    public Task Completion => _completion.Task;

    // Why it closed, as the end that said so put it. Null while it has not, and for one that only
    // dropped and was never carried on.
    public string? Reason
    {
        get
        {
            lock (_gate)
            {
                return _reason;
            }
        }
    }

    // Whether its connection has dropped and it may still be carried on.
    public bool IsPaused
    {
        get
        {
            lock (_gate)
            {
                return _pause is not null;
            }
        }
    }

    // Whether it is neither paused nor over, and no end has said that it is.
    public bool IsConnected
    {
        get
        {
            lock (_gate)
            {
                return Connected;
            }
        }
    }

    // How often it has been carried on.
    public long Resumes
    {
        get
        {
            lock (_gate)
            {
                return _resumes;
            }
        }
    }

    // True once it is connected, at once if it is. False once it is over, when it never will be.
    public Task<bool> ConnectedAsync(CancellationToken ct) => WaitAsync(connected: true, ct);

    // Completes once it is not connected, at once if it is not.
    public Task DroppedAsync(CancellationToken ct) => WaitAsync(connected: false, ct);

    private async Task<bool> WaitAsync(bool connected, CancellationToken ct)
    {
        while (true)
        {
            var changed = _changed.Next;
            lock (_gate)
            {
                if (Connected == connected || _ending)
                {
                    return Connected;
                }
            }

            await changed.WaitAsync(ct);
        }
    }

    // How many of the other end's messages have been handled: what a resume says this end has had.
    // Only meaningful while the tunnel is paused, when nothing more can be.
    public long Received => _carrier.HandledSoFar;

    // How much this end holds of what it has sent or is to send.
    public long Held => _carrier.Held;

    // How many messages the other end may not have had.
    public int Outstanding => _carrier.Outstanding;

    public bool Holds(ReadOnlySpan<byte> words) => _carrier.Holds(words);

    // How many streams are open. A tunnel that let one go for good no longer counts it.
    public int OpenStreams => _streams.Count;

    // Carries the tunnel over its first socket until that socket ends. Returns normally however it
    // does: a dropped connection is the ordinary end of one. The tunnel is then paused, or has closed.
    // The relay admits the server with `first`, ahead of anything already queued for it.
    public Task RunAsync(TunnelSocket socket, TunnelControl? first, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_over)
            {
                socket.Abort();
                return Task.CompletedTask;
            }

            _socket = socket;
        }

        return _running = CarryAsync(socket, first, ct);
    }

    // Carries a tunnel on over another socket, for an end that has had `received` of this end's
    // messages. The relay says what it has had itself, ahead of everything else (`answers`); the server
    // already did when it asked. `attempt` is the server's count of its tries.
    //
    // Whatever socket it still has is dropped, and its reader has stopped before anything is counted:
    // the relay may not know that its socket is dead, and a message handled after the count was taken
    // would be sent again and handled twice.
    public async Task<Resumption> ResumeAsync(
        TunnelSocket socket, long received, long attempt, bool answers, CancellationToken ct)
    {
        if (!_resumable)
        {
            return new Resumption.Impossible();
        }

        await _resuming.WaitAsync(ct);
        try
        {
            if (attempt <= _attempt)
            {
                return new Resumption.Overtaken();
            }

            _attempt = attempt;
            lock (_gate)
            {
                _socket?.Abort();
            }

            await _running;
            TimeSpan paused;
            int sent;
            lock (_gate)
            {
                if (_ending || _pause is not { } pause || _carrier.StartAgainAfter(received) is not { } left)
                {
                    return new Resumption.Impossible();
                }

                sent = left;
                paused = _clock.GetElapsedTime(pause.Since);
                pause.Timer?.Dispose();
                _pause = null;
                _socket = socket;
                _resumes++;
            }

            _changed.Fire();
            _running = CarryAsync(socket, answers ? new TunnelResumed(_carrier.HandledSoFar) : null, ct);
            return new Resumption.CarriedOn(paused, sent, _running);
        }
        finally
        {
            _resuming.Release();
        }
    }

    private async Task CarryAsync(TunnelSocket socket, TunnelControl? first, CancellationToken ct)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var writing = WriteAsync(socket, first, ending.Token);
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
            // Never left writing for a reader that is gone: a send the other end does not take may
            // never end, and what comes next waits for this.
            socket.Abort();
            await writing;
            Ended(socket);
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

    // Says the tunnel is over, and why, and lets the other end close its side; it closes once that has
    // been answered, or at once when there is no connection to say it on. Nothing carries it on from
    // here, whatever the other end is doing.
    public async Task CloseAsync(WebSocketCloseStatus status, string reason)
    {
        TunnelSocket? socket;
        var over = false;
        lock (_gate)
        {
            _reason ??= reason;
            _ending = true;
            socket = _socket;
            if (socket is null)
            {
                over = OverNow();
            }
        }

        _changed.Fire();
        if (over)
        {
            Shut();
        }

        if (socket is not null)
        {
            await socket.CloseAsync(status, reason);
        }
    }

    public ValueTask DisposeAsync()
    {
        bool over;
        lock (_gate)
        {
            _socket?.Abort();
            over = OverNow();
        }

        if (over)
        {
            Shut();
        }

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
            WithdrawEnded();
            _carrier.Post(FrameOf(Frame.Close, id, []));
        }

        _carrier.Reconsider();
    }

    internal void SendReset(uint id, string reason)
    {
        _streams.TryRemove(id, out _);
        WithdrawEnded();
        _carrier.Post(FrameOf(Frame.Reset, id, Encoding.UTF8.GetBytes(reason)));
        _carrier.Reconsider();
    }

    // After a pause, nothing more may arrive of what this end wrote on a stream that it opened and has
    // ended. Whoever opened one is the client of what it carries, and a client that hangs up no longer
    // wants what it asked for: carried on a minute later, it would still be done. Nothing is added to it
    // meanwhile (SendDataAsync). What was written on a stream the other end opened is the answer to that
    // end's own request, and may be all written just before the close, so it always arrives.
    //
    // Only a pause gives anything up, as it starts for a stream that had ended and as it ends for one
    // that ends during it. A stream is forgotten before it asks whether there is a pause, and a pause is
    // there before it asks which streams are, so one of the two always sees the other. Over a tunnel
    // that stays connected, what was written arrives, however soon its stream was ended.
    private void WithdrawEnded()
    {
        if (IsPaused)
        {
            _carrier.Replace(message => DataOf(message) is { } id && id % 2 == _parity && !_streams.ContainsKey(id)
                ? FrameOf(Frame.Data, id, [])
                : null);
        }
    }

    // The stream that it is data of, where there is any.
    private static uint? DataOf(TunnelCarrier.Message message) =>
        message.Type == WebSocketMessageType.Binary
        && message.Bytes.Length > HeaderLength
        && (Frame)message.Bytes.Span[0] is Frame.Data
            ? BinaryPrimitives.ReadUInt32BigEndian(message.Bytes.Span[1..])
            : null;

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
    private async Task WriteAsync(TunnelSocket socket, TunnelControl? first, CancellationToken ct)
    {
        try
        {
            await _carrier.WriteAsync(socket, first, ct);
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
                Accept(id, Encoding.UTF8.GetString(payload.Span[..Math.Min(payload.Length, MaxTag)]));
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

    // Its socket is gone, and its reader and writer with it: the tunnel is over if an end said so, and
    // waits to be carried on if it can be.
    private void Ended(TunnelSocket socket)
    {
        var over = false;
        lock (_gate)
        {
            _socket = null;
            if (_over)
            {
                return;
            }

            if (_resumable && !_ending && !TunnelProtocol.Ends(socket.Reason))
            {
                var pause = new Pause(_clock.GetTimestamp());
                _pause = pause;
                pause.Timer = _clock.CreateTimer(_ => Expired(pause), null, _wait, Timeout.InfiniteTimeSpan);
                _changed.Fire();
            }
            else
            {
                _reason ??= socket.Reason;
                over = OverNow();
            }
        }

        if (over)
        {
            Shut();
        }
        else
        {
            // Before anything can carry the tunnel on, which waits for this (ResumeAsync).
            WithdrawEnded();
        }
    }

    // Nobody carried it on in time. A timer may fire just as somebody does, and then it is no longer
    // the pause it was made for.
    private void Expired(Pause pause)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_pause, pause))
            {
                return;
            }

            OverNow();
        }

        Shut();
    }

    // Under the gate: nothing carries it on from here. False when it already was, and whoever made it
    // so is the one to shut it.
    private bool OverNow()
    {
        if (_over)
        {
            return false;
        }

        _ending = true;
        _over = true;
        _pause?.Timer?.Dispose();
        _pause = null;
        return true;
    }

    // Once, by whoever made it over, and outside the gate: what waits on the tunnel's close runs here.
    private void Shut()
    {
        _changed.Fire();
        _closed.Cancel();
        _carrier.End();
        foreach (var id in _streams.Keys)
        {
            if (_streams.TryRemove(id, out var stream))
            {
                stream.EndedByPeer("the tunnel closed");
            }
        }

        _completion.TrySetResult();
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