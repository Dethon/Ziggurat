using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using Tests.Integration.Fixtures;

namespace Tests.Integration.AppsRunner;

// The real runner with everything said to it kept: what the apps server dials, passing each connection on
// untouched, so a test can say how many scripts ran and what of anybody's ever reached the runner.
public sealed class RecordingRunner : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly int _port;
    private readonly ConcurrentQueue<string> _toRunner = new();
    private int _runs;

    private RecordingRunner(WebApplication app, int port) => (_app, _port) = (app, port);

    public string Address => $"ws://127.0.0.1:{_port}/";

    // Connections made, each a run asked for.
    public int Runs => Volatile.Read(ref _runs);

    public IReadOnlyList<string> SentToRunner => [.. _toRunner];

    // Told each message of the runner's before it is passed on, so a test can act while a run is under way;
    // an IOException from it ends the connection there.
    public Func<string, Task>? FromRunner { get; set; }

    // What the runner said, as it is passed on: a run's time, say, as a test needs it.
    public Func<string, string>? Rewriting { get; set; }

    // How the runner would end a run out of its time, in place of how it did end: for a test of what follows
    // from that, which a real limit, short enough to wait out, would leave to the machine's speed.
    public static string OutOfTime(string said) =>
        said.Contains("\"type\":\"end\"") ? "{\"type\":\"end\",\"outcome\":\"deadline\",\"ms\":5000}" : said;

    // Held at the door for as long as this takes, as a runner that takes a connection and never answers does.
    public Func<Task>? Dialled { get; set; }

    // The most runs there were at once.
    public int MostAtOnce { get; private set; }

    private readonly Lock _most = new();
    private int _now;

    // Turned away at the door, as a runner that is down or starting is.
    public volatile bool Down;

    public static async Task<RecordingRunner> StartAsync(Uri runner)
    {
        RecordingRunner? relay = null;
        var (port, app) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));
            var built = builder.Build();
            built.UseWebSockets();
            built.Run(context => relay!.RelayAsync(context, runner));
            return built;
        });
        return relay = new RecordingRunner(app, port);
    }

    private async Task RelayAsync(HttpContext context, Uri runner)
    {
        if (Down)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        await (Dialled?.Invoke().WaitAsync(context.RequestAborted) ?? Task.CompletedTask);
        var ct = context.RequestAborted;
        using var real = await DialAsync(runner, ct);
        if (real is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        Interlocked.Increment(ref _runs);
        _toRunner.Enqueue($"{context.Request.Path}{context.Request.QueryString}");
        // But the handshake's key: random, and the socket's own to make, so it can spell anything looked for here.
        foreach (var header in context.Request.Headers.Where(header => header.Key != HeaderNames.SecWebSocketKey))
        {
            _toRunner.Enqueue($"{header.Key}: {header.Value}");
        }

        using var asked = await context.WebSockets.AcceptWebSocketAsync();
        var now = Interlocked.Increment(ref _now);
        lock (_most)
        {
            MostAtOnce = Math.Max(MostAtOnce, now);
        }

        var ended = await Task.WhenAny(
            PumpAsync(asked, real, Keep, said => said, ct),
            PumpAsync(real, asked, said => FromRunner?.Invoke(said) ?? Task.CompletedTask, said => Rewriting?.Invoke(said) ?? said, ct));
        Interlocked.Decrement(ref _now);
        real.Abort();
        // Only where it was cut: after a close that was passed on, an abort can take what was sent before it,
        // the end of the run among it, back from a reader that has not got to it yet.
        if (!await ended)
        {
            asked.Abort();
        }
    }

    // The runner, dialled before the apps server's connection is taken, and dialled again if the way there
    // drops it: that way is Docker Desktop's port forwarding, which the deployment never goes through, and a
    // connection dropped once taken would be a run the apps server counts as made and lost, which no test of
    // what runs and what they told means to see. Never reached is a runner that is down.
    private static async Task<ClientWebSocket?> DialAsync(Uri runner, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var real = new ClientWebSocket();
            try
            {
                await real.ConnectAsync(runner, ct);
                return real;
            }
            catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException && !ct.IsCancellationRequested)
            {
                real.Dispose();
                if (attempt == 5)
                {
                    return null;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), ct);
            }
        }
    }

    private Task Keep(string sent)
    {
        _toRunner.Enqueue(sent);
        return Task.CompletedTask;
    }

    // Whether it ended with a close, passed on.
    private static async Task<bool> PumpAsync(WebSocket from, WebSocket to, Func<string, Task> passing, Func<string, string> rewriting, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (true)
            {
                var read = await from.ReceiveAsync(buffer, ct);
                if (read.MessageType == WebSocketMessageType.Close)
                {
                    await to.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct);
                    return true;
                }

                message.Write(buffer, 0, read.Count);
                if (read.EndOfMessage)
                {
                    var said = Encoding.UTF8.GetString(message.ToArray());
                    await passing(said);
                    await to.SendAsync(Encoding.UTF8.GetBytes(rewriting(said)).AsMemory(), read.MessageType, true, ct);
                    message.SetLength(0);
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Either side gone ends the run, as it would with nothing between them.
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync(new CancellationToken(true));
        await _app.DisposeAsync();
        TestPort.Release(_port);
    }
}