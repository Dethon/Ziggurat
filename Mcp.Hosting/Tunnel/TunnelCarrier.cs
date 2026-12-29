using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.WebSockets;
using Domain.DTOs.Tunnel;

namespace Mcp.Hosting.Tunnel;

// What one end sends, in order, over whichever socket it has. Everything goes through the one writer,
// so nothing that has to be said — an ack, a credit, a close — waits for a caller to come and say it.
//
// On a counted tunnel (protocol 2) both ends count the messages of each direction, from the first after
// the tunnel was admitted, and number none: a WebSocket delivers in order, so the counts are the
// numbers. What was sent is kept until the other end says that many have arrived, in an ack, which is
// not itself counted. On any other a message is let go as soon as it is written.
internal sealed class TunnelCarrier(bool counted, Action violated)
{
    // What every message costs to hold besides its bytes, so that a great many tiny ones are bounded as
    // a few large ones are. Both ends charge it, and a stream's window counts it too.
    internal const int Overhead = 64;

    // What may be held, written or not, before whatever can wait does.
    internal const long Roomy = 4 * 1024 * 1024;

    // And what may be held at all. Only what never waits gets here, and only from a peer that has
    // stopped acknowledging.
    internal const long AtMost = 8 * 1024 * 1024;

    // What may be queued for the socket ahead of the next message. Small, because whatever is queued
    // goes first: a short call behind megabytes of a file waits for all of them on a slow line.
    private const long Queued = 128 * 1024;

    // An ack goes once this much has arrived since the last, or this long after the first of it.
    private const long AckAfter = 256 * 1024;
    private static readonly TimeSpan _ackWithin = TimeSpan.FromMilliseconds(50);

    private readonly Lock _gate = new();
    private readonly LinkedList<Message> _held = [];
    private readonly Pulse _work = new();
    private readonly Pulse _room = new();

    // The first message the socket has not been given, and how many came before it.
    private LinkedListNode<Message>? _next;
    private long _given;

    // How many are let go of, because they arrived (or, uncounted, were written).
    private long _gone;
    private long _size;
    private long _queued;
    private bool _ended;

    private long _received;
    private long _unacknowledgedBytes;
    private long _ackDue;

    // A message as it is held. The bytes are its own, never a pooled buffer's, since they may be sent
    // again long after whoever wrote them is gone.
    internal sealed record Message(WebSocketMessageType Type, ReadOnlyMemory<byte> Bytes)
    {
        public long Cost => Bytes.Length + Overhead;
    }

    // Queues a message once there is room. False when it is no longer wanted by then (its stream ended).
    public async Task<bool> SendAsync(Message message, Func<bool> wanted, CancellationToken ct)
    {
        while (true)
        {
            var room = _room.Next;
            lock (_gate)
            {
                ThrowIfEnded();
                if (!wanted())
                {
                    return false;
                }

                if (_size < Roomy && _queued < Queued)
                {
                    Hold(message);
                    return true;
                }
            }

            await room.WaitAsync(ct);
        }
    }

    // Queues what must never wait for room, because what frees room may be waiting for it. Nothing is
    // merged into it or dropped for it: a message not yet acknowledged may already have arrived.
    public void Post(Message message)
    {
        bool tooMuch;
        lock (_gate)
        {
            if (_ended)
            {
                return;
            }

            Hold(message);
            tooMuch = counted && _size > AtMost;
        }

        if (tooMuch)
        {
            violated();
        }
    }

    // How many of the other end's messages have been handled. Only worth asking once the reader has
    // stopped: one handled after it was asked would be sent again and handled twice.
    public long HandledSoFar
    {
        get
        {
            lock (_gate)
            {
                return _received;
            }
        }
    }

    // How much is held, written or not.
    public long Held
    {
        get
        {
            lock (_gate)
            {
                return _size;
            }
        }
    }

    // How many messages the other end may not have had: sent and not acknowledged, or not yet sent.
    public int Outstanding
    {
        get
        {
            lock (_gate)
            {
                return _held.Count;
            }
        }
    }

    // Whether a message the other end may not have had says this.
    public bool Holds(ReadOnlySpan<byte> words)
    {
        lock (_gate)
        {
            foreach (var message in _held)
            {
                if (message.Bytes.Span.IndexOf(words) >= 0)
                {
                    return true;
                }
            }

            return false;
        }
    }

    // Starts again, for a new socket, from the first message the other end has not had: how many there
    // are to send again or for the first time, or null when that many is not something it can have had.
    // What this end has had goes with its own answer, so no ack of it is still owed.
    public int? StartAgainAfter(long arrived)
    {
        int left;
        lock (_gate)
        {
            if (_ended || arrived < _gone || arrived > _given)
            {
                return null;
            }

            LetGo(arrived);
            _next = _held.First;
            _given = _gone;
            _queued = _size;
            _unacknowledgedBytes = 0;
            left = _held.Count;
        }

        _room.Fire();
        return left;
    }

    // Puts these in place of messages that the other end may not have had. Each is still one message, so
    // both ends count alike, and one that did arrive is passed over as it always is. Only the messages
    // not yet written for this socket are still queued: one being written now is let go of as what it was
    // when it was taken (Written).
    public void Replace(Func<Message, Message?> replacement)
    {
        lock (_gate)
        {
            var queued = false;
            for (var node = _held.First; node is not null; node = node.Next)
            {
                queued |= node == _next;
                if (replacement(node.Value) is not { } replaced)
                {
                    continue;
                }

                var less = node.Value.Cost - replaced.Cost;
                _size -= less;
                _queued -= queued ? less : 0;
                node.Value = replaced;
            }
        }

        _room.Fire();
    }

    // Somebody waiting for room may no longer want it.
    public void Reconsider() => _room.Fire();

    // Nothing more is sent, and whoever waits to is told.
    public void End()
    {
        lock (_gate)
        {
            _ended = true;
            _held.Clear();
            _next = null;
            _size = 0;
            _queued = 0;
        }

        _room.Fire();
        _work.Fire();
    }

    // A message arrived and was handled, so the other end may let go of it once it is told.
    public void Received(int bytes)
    {
        if (!counted)
        {
            return;
        }

        bool wake;
        lock (_gate)
        {
            _received++;
            var first = _unacknowledgedBytes == 0;
            var before = _unacknowledgedBytes;
            _unacknowledgedBytes += bytes + Overhead;
            if (first)
            {
                _ackDue = Stopwatch.GetTimestamp() + (long)(_ackWithin.TotalSeconds * Stopwatch.Frequency);
            }

            wake = first || (before < AckAfter && _unacknowledgedBytes >= AckAfter);
        }

        if (wake)
        {
            _work.Fire();
        }
    }

    // The other end has had this many. False for a count it cannot have: fewer bytes than eight, or more
    // messages than it was ever sent.
    public bool Acknowledged(ReadOnlySpan<byte> count)
    {
        if (count.Length != sizeof(long))
        {
            return false;
        }

        var arrived = BinaryPrimitives.ReadInt64BigEndian(count);
        lock (_gate)
        {
            if (arrived < _gone || arrived > _given)
            {
                return false;
            }

            LetGo(arrived);
        }

        _room.Fire();
        return true;
    }

    // Writes to this socket, after the one message that goes ahead of everything it carries, until it
    // goes away or the token is cancelled. The reader never waits for it: what the reader has to say it
    // posts here.
    public async Task WriteAsync(TunnelSocket socket, TunnelControl? first, CancellationToken ct)
    {
        if (first is not null)
        {
            await socket.SendAsync(first, ct);
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var work = _work.Next;
            var (message, isAck, wait) = Take();
            if (message is null)
            {
                // Never a delay raced against it: one that lost would stay until the tunnel ended.
                await work.WaitAsync(wait, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                continue;
            }

            await socket.SendAsync(message.Type, message.Bytes, ct);
            if (!isAck)
            {
                Written(message);
            }
        }
    }

    private (Message? Message, bool IsAck, TimeSpan Wait) Take()
    {
        lock (_gate)
        {
            if (_unacknowledgedBytes > 0 && !_ended)
            {
                var left = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), _ackDue);
                if (_unacknowledgedBytes >= AckAfter || left <= TimeSpan.Zero)
                {
                    _unacknowledgedBytes = 0;
                    return (TunnelMux.AckOf(_received), true, default);
                }

                if (_next is null)
                {
                    return (null, false, left);
                }
            }

            if (_next is null)
            {
                return (null, false, Timeout.InfiniteTimeSpan);
            }

            var message = _next.Value;
            _next = _next.Next;
            _given++;
            return (message, false, default);
        }
    }

    private void Written(Message message)
    {
        lock (_gate)
        {
            if (_ended)
            {
                return;
            }

            _queued -= message.Cost;
            if (!counted)
            {
                LetGo(_given);
            }
        }

        _room.Fire();
    }

    private void Hold(Message message)
    {
        var node = _held.AddLast(message);
        _next ??= node;
        _size += message.Cost;
        _queued += message.Cost;
        _work.Fire();
    }

    private void LetGo(long arrived)
    {
        while (_gone < arrived && _held.First is { } first)
        {
            _size -= first.Value.Cost;
            _held.RemoveFirst();
            _gone++;
        }
    }

    private void ThrowIfEnded()
    {
        if (_ended)
        {
            throw new IOException("the tunnel closed");
        }
    }
}