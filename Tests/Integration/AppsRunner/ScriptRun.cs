using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tests.Integration.AppsRunner;

// One run as whoever dials the runner sees it: a connection that sends the script, answers the calls it
// makes and keeps everything the runner said until it said how the run ended.
public sealed class ScriptRun : IAsyncDisposable
{
    private static readonly TimeSpan _patience = TimeSpan.FromMinutes(1);

    private readonly ClientWebSocket _socket = new();
    private readonly List<JsonObject> _said = [];

    public IReadOnlyList<JsonObject> Said => _said;

    public IReadOnlyList<string> Logs => [.. _said.Where(m => TypeOf(m) == "log").Select(m => m["text"]!.GetValue<string>())];

    public static async Task<ScriptRun> StartAsync(Uri runner, string script, TimeSpan? deadline = null)
    {
        var run = new ScriptRun();
        using var patience = new CancellationTokenSource(_patience);
        await run._socket.ConnectAsync(runner, patience.Token);
        await run.SendAsync(new JsonObject
        {
            ["type"] = "run",
            ["script"] = script,
            ["deadlineMs"] = (int)(deadline ?? TimeSpan.FromSeconds(20)).TotalMilliseconds
        });
        return run;
    }

    // The whole run: each call answered with what `answer` makes of its name and arguments, until the end.
    // Unanswering, its calls are read and left: a run whose claim is how a flood of them ends. Answered,
    // the launcher closes on answers it never read, and a socket closed with bytes unread is reset, which
    // took the run's end with it from a client still answering the backlog on a loaded machine.
    public static async Task<(JsonObject End, ScriptRun Run)> ToItsEndAsync(
        Uri runner, string script, TimeSpan? deadline = null, Func<string, JsonNode?, JsonNode?>? answer = null,
        bool answering = true)
    {
        await using var run = await StartAsync(runner, script, deadline);
        return (await run.EndAsync(answer, answering), run);
    }

    // A script run straight after one that took the container's memory, which the kernel gives back only so
    // fast: on a machine whose every core is busy its process may not say it is ready within the launcher's
    // five seconds, and the run ends "unstarted" having run nothing. What these tests claim of the next
    // script is that it runs, so one that could not start yet is asked again.
    public static async Task<(JsonObject End, ScriptRun Run)> NextToItsEndAsync(Uri runner, string script)
    {
        for (var attempt = 1; ; attempt++)
        {
            var (end, run) = await ToItsEndAsync(runner, script);
            if (end["outcome"]?.GetValue<string>() != "unstarted" || attempt == 3)
            {
                return (end, run);
            }
        }
    }

    public async Task<JsonObject> EndAsync(Func<string, JsonNode?, JsonNode?>? answer = null, bool answering = true)
    {
        while (await NextAsync() is { } message)
        {
            switch (TypeOf(message))
            {
                case "end":
                    return message;
                case "call" when answering:
                    await AnswerAsync(new JsonObject
                    {
                        ["type"] = "answer",
                        ["id"] = message["id"]!.DeepClone(),
                        ["value"] = answer?.Invoke(message["name"]!.GetValue<string>(), message["args"])
                    });
                    break;
            }
        }

        throw new InvalidOperationException("the runner closed the connection without saying how the run ended");
    }

    // What the runner says next, or null once it has closed the connection.
    public async Task<JsonObject?> NextAsync()
    {
        using var patience = new CancellationTokenSource(_patience);
        using var text = new MemoryStream();
        var buffer = new byte[16 * 1024];
        WebSocketReceiveResult received;
        do
        {
            received = await _socket.ReceiveAsync(buffer, patience.Token);
            if (received.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            text.Write(buffer, 0, received.Count);
        } while (!received.EndOfMessage);

        var message = JsonNode.Parse(text.ToArray())!.AsObject();
        _said.Add(message);
        return message;
    }

    public async Task SendAsync(JsonObject message)
    {
        using var patience = new CancellationTokenSource(_patience);
        await _socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString(JsonSerializerOptions.Web)),
            WebSocketMessageType.Text, true, patience.Token);
    }

    // A run may end while its call is being answered; how it ended is still to be read.
    private async Task AnswerAsync(JsonObject answer)
    {
        try
        {
            await SendAsync(answer);
        }
        catch (WebSocketException)
        {
            Unanswered++;
        }
    }

    // How many answers found the run already over.
    public int Unanswered { get; private set; }

    // Gone with no goodbye, as a server that stopped is.
    public void Drop() => _socket.Abort();

    public ValueTask DisposeAsync()
    {
        _socket.Dispose();
        return ValueTask.CompletedTask;
    }

    private static string TypeOf(JsonObject message) => message["type"]!.GetValue<string>();
}