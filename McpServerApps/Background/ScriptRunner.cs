using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.DTOs.Metrics;
using Domain.Tools;
using McpServerApps.Settings;
using Microsoft.Extensions.Logging;

namespace McpServerApps.Background;

// One script run in the apps runner (DockerCompose/apps-runner), over one connection: the script goes out
// on it, each call the script makes comes back and is answered, and the last message says how it ended.
// The connection is the run. Nothing sent says whose it is or opens anything: the script's text, its time
// and what its calls are answered with.
//
// What comes back is a script's word, passed on by a launcher that shares its container: read strictly,
// and bounded, its calls by number too. This holds the time as well as the launcher does, so a runner
// that stops answering ends the run here.
public sealed class ScriptRunner(AppsSettings settings, TimeProvider clock, ILogger<ScriptRunner> logger)
{
    // How long a connection, and all that is not the script's own time (its process starting and ending),
    // may take. The launcher gives a start five seconds.
    private static readonly TimeSpan _connecting = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _aside = TimeSpan.FromSeconds(15);

    // The launcher's bound on a line is a million characters, at most three bytes each, in an envelope.
    private const int MaxMessageBytes = 4 * 1024 * 1024;
    private const int CallsAtOnce = 4;
    // Read by a JSON parser alone, never in a page: escaped no more than JSON needs, so a page's text is not
    // several times its size on the way.
    private static readonly JsonSerializerOptions _plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // `record`, where there is one, is kept as the run goes.
    public async Task<ScriptEnd> RunAsync(string script, ScriptCalls calls, CancellationToken ct, ScriptRecord? record = null)
    {
        using var socket = new ClientWebSocket();
        try
        {
            using var connecting = new CancellationTokenSource(_connecting, clock);
            using var dialling = CancellationTokenSource.CreateLinkedTokenSource(ct, connecting.Token);
            await socket.ConnectAsync(new Uri(settings.Background.Runner), dialling.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or SocketException or HttpRequestException
                                   || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("The apps runner could not be reached: {Failure}", ex.GetType().Name);
            return new ScriptEnd(ScriptEnd.Unreachable, null);
        }

        using var time = new CancellationTokenSource(settings.Background.Deadline + _aside, clock);
        using var running = CancellationTokenSource.CreateLinkedTokenSource(ct, time.Token);
        using var sending = new SemaphoreSlim(1, 1);
        using var answering = new SemaphoreSlim(CallsAtOnce, CallsAtOnce);
        var answers = new List<Task>();
        // Since when what it asked for has been asked: null while it waits for its turn.
        var unanswered = new ConcurrentDictionary<long, (string Name, long? Asked)>();
        var stalled = false;
        try
        {
            await SendAsync(socket, sending, Bytes(new JsonObject
            {
                ["type"] = "run", ["script"] = script, ["deadlineMs"] = (int)settings.Background.Deadline.TotalMilliseconds
            }), running.Token);
            while (await ReceiveAsync(socket, running.Token) is { } message)
            {
                switch (message)
                {
                    case ScriptMessage.Call call when answers.Count < settings.Background.MaxCalls:
                        unanswered[call.Id] = (call.Name, null);
                        answers.Add(answerAsync(call));
                        break;
                    // Answered before the next message is read, so however many there are, one waits at a time.
                    case ScriptMessage.Call { Id: var id, Name: var name }:
                        var past = new ScriptAnswer.Refused(ToolError.Result(
                            ToolError.Codes.QuotaExceeded, $"A run makes at most {settings.Background.MaxCalls} calls.",
                            "Read more at once, such as one query in place of many reads."));
                        record?.Answered(name, past);
                        await SendAsync(socket, sending, Bytes(AnswerTo(id, past)), running.Token);
                        break;
                    case ScriptMessage.Log { Entry: var entry }:
                        record?.Said(entry);
                        break;
                    case ScriptMessage.End { Outcome: var outcome, Error: var error, Took: var took }:
                        var waiting = unanswered.Values.ToList();
                        return new ScriptEnd(outcome, error)
                        {
                            Took = took,
                            Waiting = [.. waiting.Select(call => call.Name).Distinct()],
                            Stalled = Volatile.Read(ref stalled) || waiting.Any(call => call.Asked is { } asked && lost(asked))
                        };
                }
            }

            return new ScriptEnd(ScriptEnd.Lost, null);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or JsonException
                                   || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("A run in the apps runner was lost: {Failure}", ex.GetType().Name);
            return new ScriptEnd(ScriptEnd.Lost, null);
        }
        finally
        {
            // What a run is still waiting for ends with it, before it is over here.
            await running.CancelAsync();
            await Task.WhenAll(answers);
            socket.Abort();
        }

        // Its time is from when the script made it, the wait for its turn included, so that it is refused in
        // time however many the script makes at once.
        async Task answerAsync(ScriptMessage.Call call)
        {
            using var limit = new CancellationTokenSource(settings.Background.CallTimeout, clock);
            using var calling = CancellationTokenSource.CreateLinkedTokenSource(running.Token, limit.Token);
            try
            {
                if (!await isItsTurnAsync(calling.Token))
                {
                    await sayAsync(call, say(call, outOfTime()));
                    return;
                }

                try
                {
                    var asked = clock.GetTimestamp();
                    unanswered[call.Id] = (call.Name, asked);
                    var answer = await answerOrRefuseAsync(call, limit.Token, calling.Token);
                    // However it was then answered: what gave up on it may have made its own answer of that.
                    if (answer.Answer.Stalled || (limit.IsCancellationRequested && lost(asked)))
                    {
                        Volatile.Write(ref stalled, true);
                    }

                    await sayAsync(call, answer);
                }
                finally
                {
                    answering.Release();
                }
            }
            catch (Exception ex) when (running.IsCancellationRequested
                                       || ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
            {
                // The run is over: there is nobody to answer, and however what was asked for it then ended says
                // nothing of how the run did.
            }
        }

        // False where its time ran out first. Nothing was asked for it: what took it was the script's other calls.
        async Task<bool> isItsTurnAsync(CancellationToken calling)
        {
            try
            {
                await answering.WaitAsync(calling);
                return true;
            }
            catch (OperationCanceledException) when (!running.IsCancellationRequested)
            {
                return false;
            }
        }

        async Task sayAsync(ScriptMessage.Call call, (ScriptAnswer Answer, byte[] Message) said)
        {
            record?.Answered(call.Name, said.Answer);
            await SendAsync(socket, sending, said.Message, running.Token);
            unanswered.TryRemove(call.Id, out _);
        }

        // However a call fails here, the script is answered, with what can be sent: unanswered, it would wait
        // out its time.
        async Task<(ScriptAnswer Answer, byte[] Message)> answerOrRefuseAsync(
            ScriptMessage.Call call, CancellationToken limit, CancellationToken calling)
        {
            try
            {
                return say(call, call.Cut
                    ? new ScriptAnswer.Refused(ToolError.Result(ToolError.Codes.InvalidArgument,
                        "What was sent has half of a character, as a string cut through an emoji does.",
                        "Cut text by its characters ([...text].slice), or mend it (text.toWellFormed())."))
                    : await calls(call.Name, call.Args, calling));
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested && !running.IsCancellationRequested)
            {
                return say(call, outOfTime());
            }
            catch (Exception ex) when (!running.IsCancellationRequested)
            {
                // Its type alone: what failed may hold what the run read.
                logger.LogError("A background script's call failed here: {Failure}", ex.GetType().Name);
                return say(call, new ScriptAnswer.Refused(
                    ToolError.Result(ToolError.Codes.InternalError, "The call failed on the server.", "Try it again at the next run.")));
            }
        }

        // Half of what a call has, gone on one that was asked and not answered, is what it asked not answering,
        // whether the call's time or the run's ended it.
        bool lost(long asked) => clock.GetElapsedTime(asked) >= settings.Background.CallTimeout / 2;

        ScriptAnswer outOfTime() => new ScriptAnswer.Refused(ToolError.Result(ToolError.Codes.Timeout,
            $"It had no answer within the {settings.Background.CallTimeout.TotalSeconds:0.#} seconds a call has, so it was given up.",
            "Ask for less at once, or go on without it; what was asked may not be answering now."));

        static (ScriptAnswer, byte[]) say(ScriptMessage.Call call, ScriptAnswer answer) => (answer, Bytes(AnswerTo(call.Id, answer)));
    }

    private static JsonObject AnswerTo(long id, ScriptAnswer answer)
    {
        var message = new JsonObject { ["type"] = "answer", ["id"] = id };
        switch (answer)
        {
            case ScriptAnswer.Value { Json: var value }:
                message["value"] = value;
                break;
            case ScriptAnswer.Refused { Envelope: var envelope }:
                message["error"] = envelope;
                break;
        }

        return message;
    }

    private static byte[] Bytes(JsonObject message) => JsonSerializer.SerializeToUtf8Bytes(message, _plain);

    private static async Task SendAsync(ClientWebSocket socket, SemaphoreSlim sending, byte[] message, CancellationToken ct)
    {
        await sending.WaitAsync(ct);
        try
        {
            await socket.SendAsync(message, WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            sending.Release();
        }
    }

    // The next message, or null once the runner has closed the connection.
    private static async Task<ScriptMessage?> ReceiveAsync(ClientWebSocket socket, CancellationToken ct)
    {
        using var body = new MemoryStream();
        var buffer = new byte[16 * 1024];
        ValueWebSocketReceiveResult received;
        do
        {
            received = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (received.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            if (body.Length + received.Count > MaxMessageBytes)
            {
                throw new IOException("the apps runner sent more than a message may be");
            }

            body.Write(buffer, 0, received.Count);
        } while (!received.EndOfMessage);

        return ScriptMessage.Read(Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length))
               ?? throw new IOException("the apps runner sent no message this server knows");
    }
}

// How each call of one run is answered, whoever it is for: the run's own, never the script's word.
public delegate Task<ScriptAnswer> ScriptCalls(string name, JsonNode? args, CancellationToken ct);

public abstract record ScriptAnswer
{
    // Made without something that did not answer in the time it had, less than the call's own.
    public bool Stalled { get; init; }

    public sealed record Value(JsonNode? Json) : ScriptAnswer;

    // Thrown to the script with the envelope's fields.
    public sealed record Refused(JsonObject Envelope) : ScriptAnswer
    {
        public Refused(ToolErrorResult error) : this(error.ToNode())
        {
        }
    }
}

public sealed record ScriptLog(string Level, string Text);

public sealed record ScriptError(string Name, string Message, string? Stack);

// How a run ended: the launcher's word (launcher.mjs), or this server's where the launcher had none.
public sealed record ScriptEnd(string Outcome, ScriptError? Error)
{
    // How long the script ran, its waits included, from when it was sent to its process: the launcher's word,
    // null where it had none.
    public TimeSpan? Took { get; init; }

    // The calls it was still waiting on as it ended.
    public IReadOnlyList<string> Waiting { get; init; } = [];

    // A call that was asked had no answer for at least half the time one has (Background:CallTimeout), when that
    // or the run's own time ran out, or was answered without something that did not answer in time
    // (ScriptAnswer.Stalled): what it asked was not answering, and the time it lost there is not its own.
    public bool Stalled { get; init; }

    public const string Done = BackgroundRunOutcomes.Done;

    // It ran out of time (Background:Deadline).
    public const string Deadline = BackgroundRunOutcomes.Deadline;

    // None of the script ran: another was running, or no process could be started for it.
    public const string Busy = "busy";
    public const string Unstarted = "unstarted";

    // This server's own: the runner could not be dialled, or stopped answering.
    public const string Unreachable = "unreachable";
    public const string Lost = "lost";

    public bool NeverRan => Outcome is Busy or Unstarted or Unreachable;

    // The launcher's words for it (launcher.mjs). Kept where an app's author reads them, so nothing else it
    // might say is one.
    internal static readonly IReadOnlyList<string> _said =
        [Done, "threw", Deadline, "memory", "output", "protocol", "died", Busy, Unstarted];
}

// A message of the launcher's, read by its exact shape, or null.
internal abstract record ScriptMessage
{
    // Cut: what it said had half of a character (HalfCharacters). What it sent cannot be had, so Args is null.
    public sealed record Call(long Id, string Name, JsonNode? Args, bool Cut) : ScriptMessage;

    public sealed record Log(ScriptLog Entry) : ScriptMessage;

    public sealed record End(string Outcome, ScriptError? Error, TimeSpan? Took = null) : ScriptMessage;

    private static readonly JsonDocumentOptions _strict = new() { AllowDuplicateProperties = false };

    // Throws a JsonException for what is no JSON, the same key twice included, unless it is cut: replaced, two
    // keys may be one.
    public static ScriptMessage? Read(string said)
    {
        var whole = HalfCharacters.Replaced(said);
        var cut = whole != said;
        using var document = JsonDocument.Parse(whole, cut ? default : _strict);
        var message = document.RootElement;
        if (message.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return Text(message, "type") switch
        {
            "call" when message.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
                                                                && id.TryGetInt64(out var number) && Text(message, "name") is { } name =>
                new Call(number, name, cut || !message.TryGetProperty("args", out var args) ? null : JsonNode.Parse(args.GetRawText()), cut),
            "log" when Text(message, "level") is { } level && Text(message, "text") is { } text => new Log(new ScriptLog(level, text)),
            "end" when Text(message, "outcome") is { } outcome && ScriptEnd._said.Contains(outcome) =>
                new End(outcome, message.TryGetProperty("error", out var error) ? ErrorOf(error) : null, TookOf(message)),
            _ => null
        };
    }

    private static TimeSpan? TookOf(JsonElement end) =>
        end.TryGetProperty("ms", out var ms) && ms.ValueKind == JsonValueKind.Number && ms.TryGetInt32(out var whole) && whole >= 0
            ? TimeSpan.FromMilliseconds(whole)
            : null;

    private static ScriptError? ErrorOf(JsonElement error) =>
        error.ValueKind == JsonValueKind.Object && Text(error, "name") is { } name && Text(error, "message") is { } message
            ? new ScriptError(name, message, Text(error, "stack"))
            : null;

    private static string? Text(JsonElement json, string field) =>
        json.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}