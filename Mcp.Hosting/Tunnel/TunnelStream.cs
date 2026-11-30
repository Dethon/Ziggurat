using System.Threading.Channels;

namespace Mcp.Hosting.Tunnel;

// One stream inside a tunnel, read and written like a socket: what the other end writes is read
// here in order, and a write here reaches the other end as data. Reading ends at the other end's
// close and throws at its reset or the tunnel's end.
//
// What arrives waits until it is read. On protocol 2 each stream may have a window's worth sent and not
// yet read, in each direction, and reading lets the other end send more: a stream nobody reads fills
// its window and holds up nothing else. On protocol 1 it waits up to a bound past which the tunnel
// stops reading for every stream.
public sealed class TunnelStream : Stream
{
    private const int BufferedFrames = 64;

    // What a full stream holds on either protocol: 64 frames of 32 KiB. A frame costs its overhead too
    // (TunnelCarrier.Overhead), so a great many tiny ones are bounded as a few large ones are.
    private const int Window = 2 * 1024 * 1024;

    private readonly TunnelMux _mux;
    private readonly bool _windowed;
    private readonly Channel<ReadOnlyMemory<byte>> _inbound;

    private readonly Lock _gate = new();
    private readonly Pulse _credited = new();

    // What this end may still send, and what the other end has sent that it has not been told was read.
    private int _window = Window;
    private int _outstanding;

    // Read since the last credit. The reader's alone.
    private int _read;

    private ReadOnlyMemory<byte> _unread;
    private int _ended;

    internal TunnelStream(TunnelMux mux, uint id, bool windowed)
    {
        _mux = mux;
        Id = id;
        _windowed = windowed;
        _inbound = windowed
            ? Channel.CreateUnbounded<ReadOnlyMemory<byte>>(new UnboundedChannelOptions { SingleReader = true })
            : Channel.CreateBounded<ReadOnlyMemory<byte>>(
                new BoundedChannelOptions(BufferedFrames) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    }

    internal uint Id { get; }

    internal bool IsEnded => Volatile.Read(ref _ended) != 0;

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (_unread.IsEmpty)
        {
            if (_inbound.Reader.TryRead(out var next))
            {
                _unread = next;
                Read(next.Length + TunnelCarrier.Overhead);
                continue;
            }

            if (!await WaitToReadAsync(cancellationToken))
            {
                return 0;
            }
        }

        var taken = Math.Min(buffer.Length, _unread.Length);
        _unread[..taken].CopyTo(buffer);
        _unread = _unread[taken..];
        return taken;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (IsEnded)
        {
            throw new IOException("the stream was closed");
        }

        await _mux.SendDataAsync(this, buffer, cancellationToken);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    // Refused or failed on this end: the other end's next read throws the reason.
    public void Reset(string reason)
    {
        if (Interlocked.Exchange(ref _ended, 1) == 0)
        {
            _inbound.Writer.TryComplete(new IOException(reason));
            _credited.Fire();
            _mux.SendReset(Id, reason);
        }
    }

    // Protocol 1: waits until there is room for it, and the tunnel's reader with it.
    internal async Task ReceiveAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        try
        {
            await _inbound.Writer.WriteAsync(data, ct);
        }
        catch (ChannelClosedException)
        {
        }
    }

    // Protocol 2: taken at once, or false when the other end has sent more than the window lets it.
    internal bool TryReceive(ReadOnlyMemory<byte> data)
    {
        lock (_gate)
        {
            _outstanding += data.Length + TunnelCarrier.Overhead;
            if (_outstanding > Window)
            {
                return false;
            }
        }

        // Refused only by a stream that has ended here, whose bytes nobody is waiting for.
        _inbound.Writer.TryWrite(data);
        return true;
    }

    // How much of `wanted` may be sent now, waiting until some of it may.
    internal async ValueTask<int> TakeWindowAsync(int wanted, CancellationToken ct)
    {
        while (_windowed)
        {
            var credited = _credited.Next;
            if (IsEnded)
            {
                throw new IOException("the stream was closed");
            }

            lock (_gate)
            {
                var taken = Math.Min(wanted, _window - TunnelCarrier.Overhead);
                if (taken > 0)
                {
                    _window -= taken + TunnelCarrier.Overhead;
                    return taken;
                }
            }

            await credited.WaitAsync(ct);
        }

        return wanted;
    }

    // Taken for a frame that was never sent.
    internal void GiveBackWindow(int taken)
    {
        lock (_gate)
        {
            _window += taken + TunnelCarrier.Overhead;
        }

        _credited.Fire();
    }

    // The other end has read this much. False for more than it was ever sent.
    internal bool TryCredit(int read)
    {
        lock (_gate)
        {
            if (read > Window - _window)
            {
                return false;
            }

            _window += read;
        }

        _credited.Fire();
        return true;
    }

    // A close (no reason) lets what already arrived be read before the end; a reset or the tunnel's
    // end throws at the next read.
    internal void EndedByPeer(string? reason)
    {
        Interlocked.Exchange(ref _ended, 1);
        _inbound.Writer.TryComplete(reason is null ? null : new IOException(reason));
        _credited.Fire();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _ended, 1) == 0)
        {
            _inbound.Writer.TryComplete();
            _credited.Fire();
            _mux.Forget(Id);
        }

        base.Dispose(disposing);
    }

    // Credited a half window at a time: a stream whose reader keeps up never stops, and what has been
    // read and not yet credited is never the whole window, so one with none left is always credited.
    private void Read(int cost)
    {
        _read += cost;
        if (!_windowed || _read < Window / 2)
        {
            return;
        }

        // Before it is sent: the other end may use it at once.
        lock (_gate)
        {
            _outstanding -= _read;
        }

        _mux.SendCredit(Id, _read);
        _read = 0;
    }

    private async Task<bool> WaitToReadAsync(CancellationToken ct)
    {
        try
        {
            return await _inbound.Reader.WaitToReadAsync(ct);
        }
        catch (ChannelClosedException closed)
        {
            throw new IOException(closed.InnerException?.Message ?? "the stream was reset", closed);
        }
    }
}