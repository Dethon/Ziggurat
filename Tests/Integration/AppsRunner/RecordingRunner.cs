using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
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

        Interlocked.Increment(ref _runs);
        _toRunner.Enqueue($"{context.Request.Path}{context.Request.QueryString}");
        foreach (var header in context.Request.Headers)
        {
            _toRunner.Enqueue($"{header.Key}: {header.Value}");
        }

        using var asked = await context.WebSockets.AcceptWebSocketAsync();
        using var real = new ClientWebSocket();
        var ct = context.RequestAborted;
        await real.ConnectAsync(runner, ct);
        await Task.WhenAny(PumpAsync(asked, real, Keep, ct), PumpAsync(real, asked, said => FromRunner?.Invoke(said) ?? Task.CompletedTask, ct));
        real.Abort();
        asked.Abort();
    }

    private Task Keep(string sent)
    {
        _toRunner.Enqueue(sent);
        return Task.CompletedTask;
    }

    private static async Task PumpAsync(WebSocket from, WebSocket to, Func<string, Task> passing, CancellationToken ct)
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
                    return;
                }

                message.Write(buffer, 0, read.Count);
                if (read.EndOfMessage)
                {
                    await passing(Encoding.UTF8.GetString(message.ToArray()));
                    await to.SendAsync(message.ToArray().AsMemory(), read.MessageType, true, ct);
                    message.SetLength(0);
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Either side gone ends the run, as it would with nothing between them.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync(new CancellationToken(true));
        await _app.DisposeAsync();
        TestPort.Release(_port);
    }
}