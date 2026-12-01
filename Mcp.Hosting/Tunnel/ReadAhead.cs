using System.IO.Pipelines;
using System.Net.Sockets;

namespace Mcp.Hosting.Tunnel;

// Copies what a client on this machine writes to a stream, and never sends the last of it once the client's
// hang-up has reached this end.
//
// Read only as fast as it can be sent, a client's bytes wait in the connection's own buffers while the
// tunnel takes no more, megabytes of them, and the connection's end waits behind them, where nothing can
// see it. So a client may have written a whole request and gone, and what it left behind would complete
// that request once the tunnel moved again.
//
// So what is in hand is sent only while there is more of it in hand, or nothing on the connection left to
// read. With more in hand, this is not the last of what the client wrote. With none, the reader has room,
// so whatever is there to read, bytes or the end, it is about to; and whichever it is, it is waited for.
// That is asked of the connection itself, so it holds however late the reader gets to run.
internal static class ReadAhead
{
    private const int Chunk = 32 * 1024;

    // Enough that the reader is ahead, and little enough for anything on the machine to connect.
    private const int Held = 256 * 1024;

    // Until the client hangs up, the stream ends or the token is cancelled. Nothing is being read or sent
    // any more once it returns.
    public static async Task CopyAsync(NetworkStream client, Stream stream, CancellationToken ct)
    {
        var pipe = new Pipe(new PipeOptions(
            pauseWriterThreshold: Held, resumeWriterThreshold: Held - Chunk, useSynchronizationContext: false));
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reading = ReadAsync(client, pipe.Writer, ending.Token);
        var sending = SendAsync(pipe.Reader, client.Socket, stream, ending.Token);
        var ended = await Task.WhenAny(reading, sending);
        await ending.CancelAsync();

        // Their buffers are shared with everyone else's, so both have let go before they are given back.
        await Task.WhenAll(reading, sending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await pipe.Writer.CompleteAsync();
        await pipe.Reader.CompleteAsync();
        await ended;
    }

    private static async Task ReadAsync(NetworkStream client, PipeWriter writer, CancellationToken ct)
    {
        while (await client.ReadAsync(writer.GetMemory(Chunk), ct) is > 0 and var read)
        {
            writer.Advance(read);
            await writer.FlushAsync(ct);
        }
    }

    private static async Task SendAsync(PipeReader reader, Socket client, Stream stream, CancellationToken ct)
    {
        while (true)
        {
            var buffer = (await reader.ReadAsync(ct)).Buffer;
            var chunk = buffer.First[..Math.Min(buffer.First.Length, Chunk)];

            // Readable is bytes or the end. Having looked at all there is, the next read waits for more.
            if (buffer.Length == chunk.Length && client.Poll(0, SelectMode.SelectRead))
            {
                reader.AdvanceTo(buffer.Start, buffer.End);
                continue;
            }

            await stream.WriteAsync(chunk, ct);
            reader.AdvanceTo(buffer.GetPosition(chunk.Length));
        }
    }
}