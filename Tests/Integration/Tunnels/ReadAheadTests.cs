using System.Net;
using System.Net.Sockets;
using Mcp.Hosting.Tunnel;
using Shouldly;

namespace Tests.Integration.Tunnels;

// What a client on this machine wrote to a back-call's port, copied into a stream that takes nothing for
// a while, as a paused tunnel's does. Over real connections, since what matters is what their buffers hide.
public class ReadAheadTests
{
    private static readonly TimeSpan _promptly = TimeSpan.FromSeconds(15);

    // However much of it the connection's buffers hid, and however fast the stream takes it once it
    // does: the last of what a client wrote is never sent after the client has hung up.
    [Theory]
    [InlineData(1_000)]
    [InlineData(100_000)]
    [InlineData(300_000)]
    [InlineData(1_000_000)]
    [InlineData(2_500_000)]
    [InlineData(4_000_000)]
    [InlineData(7_000_000)]
    [InlineData(10_000_000)]
    public async Task WhatAClientThatHasHungUpWrote_IsNeverSentWhole(int size)
    {
        for (var i = 0; i < 4; i++)
        {
            var (client, server) = await ConnectedAsync();
            using var accepted = server;
            await using var network = server.GetStream();
            var stream = new GatedStream();
            var copying = ReadAhead.CopyAsync(network, stream, CancellationToken.None);
            var writing = client.GetStream().WriteAsync(new byte[size]).AsTask();
            await Task.WhenAny(writing, Task.Delay(TimeSpan.FromMilliseconds(200)));
            client.Dispose();
            await Task.WhenAny(writing);

            // A hang-up takes a moment to arrive, longer on a busy machine, and nothing can act on one that
            // has not: begun at once, the stream was sent the whole of it 5 times in 20,000 with every core
            // busy, and never in 20,000 begun 60 ms later. What is held whole ends the copy, which waits
            // for no stream. Otherwise nothing shows that it has arrived, since it may be hidden.
            if (size <= 100_000)
            {
                await Task.WhenAny(copying).WaitAsync(_promptly);
            }
            else
            {
                await Eventually.Settle();
            }

            stream.Open();
            await Task.WhenAny(copying).WaitAsync(_promptly);

            stream.Taken.ShouldBeLessThan(size);
        }
    }

    // And one that is still there is sent all of it, in order, with nothing after it to push it on.
    [Theory]
    [InlineData(1)]
    [InlineData(32 * 1024)]
    [InlineData(1_000_000)]
    [InlineData(10_000_000)]
    public async Task WhatAClientThatIsStillThereWrote_IsAllSent(int size)
    {
        var (client, server) = await ConnectedAsync();
        using var connected = client;
        using var accepted = server;
        await using var network = server.GetStream();
        using var stopping = new CancellationTokenSource();
        var stream = new GatedStream();
        var copying = ReadAhead.CopyAsync(network, stream, stopping.Token);
        var sent = new byte[size];
        Random.Shared.NextBytes(sent);

        var writing = client.GetStream().WriteAsync(sent).AsTask();
        await Eventually.Settle();
        stream.Taken.ShouldBe(0);
        stream.Open();

        await writing.WaitAsync(_promptly);
        await Eventually.Until(() => stream.Taken == size, "all of it is sent");
        stream.Bytes.ShouldBe(sent);
        copying.IsCompleted.ShouldBeFalse();
        await stopping.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(copying.WaitAsync(_promptly));
    }

    // Little is held for a client, however much it writes: anything on the machine may connect. One that
    // always has more to be read is sent on as it is read, so by the time it has written it all, only
    // what the connection's own buffers and this hold is still to go.
    [Fact]
    public async Task AClientThatKeepsWriting_IsSentOnAsItIsRead()
    {
        const int Size = 128 * 1024 * 1024;
        var (client, server) = await ConnectedAsync();
        using var connected = client;
        using var accepted = server;
        await using var network = server.GetStream();
        using var stopping = new CancellationTokenSource();
        var stream = new GatedStream();
        stream.Open();
        var writing = client.GetStream().WriteAsync(new byte[Size]).AsTask();

        // There is more to read from the first.
        await Eventually.Until(() => server.Available > 64 * 1024, "the connection fills");
        var copying = ReadAhead.CopyAsync(network, stream, stopping.Token);
        await writing.WaitAsync(_promptly);

        stream.Taken.ShouldBeGreaterThan(Size / 2);
        await Eventually.Until(() => stream.Taken == Size, "all of it is sent");
        await stopping.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(copying.WaitAsync(_promptly));
    }

    private static async Task<(TcpClient Client, TcpClient Server)> ConnectedAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpClient { NoDelay = true };
        var accepting = listener.AcceptTcpClientAsync();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        return (client, await accepting);
    }

    // Takes nothing until it is opened, and then everything at once.
    private sealed class GatedStream : MemoryStream
    {
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _taken;

        public long Taken => Interlocked.Read(ref _taken);

        public byte[] Bytes
        {
            get
            {
                lock (_open)
                {
                    return ToArray();
                }
            }
        }

        public void Open() => _open.TrySetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await _open.Task.WaitAsync(cancellationToken);
            lock (_open)
            {
                Write(buffer.Span);
            }

            Interlocked.Add(ref _taken, buffer.Length);
        }
    }
}