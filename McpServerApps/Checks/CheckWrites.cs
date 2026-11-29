using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Tools;
using Domain.Tools.FileSystem;

namespace McpServerApps.Checks;

// What a check's page wrote, as this server forwarded it and answered it (AppPages.CallAsync), and what each of its
// asks' turns wrote nowhere (AgentAsks) — never what the page was answered or says it holds: a write made around the
// library, or by a worker no page event sees, is here; one an app's own service worker made up, never forwarded, is
// not. Kept per viewport (Begin), each under the viewport it arrived in, in the order answered; held by the check's
// app session alone, which no page can open or name.
public sealed class CheckWrites
{
    private readonly Lock _gate = new();
    private ViewportWrites _current = new();
    private int _arriving;
    private TaskCompletionSource? _settled;

    // The writes of one viewport.
    public sealed class ViewportWrites
    {
        public ConcurrentQueue<AppWriteEntry> Writes { get; } = new();
        public ConcurrentQueue<CheckAskWrites> AskWrites { get; } = new();
    }

    // The viewport opening now: what arrives from here on is its.
    public ViewportWrites Begin()
    {
        lock (_gate)
        {
            return _current = new ViewportWrites();
        }
    }

    // A write or an ask arriving: what it is answered is kept under the viewport it arrived in, once answered.
    public Arrival Arrive()
    {
        lock (_gate)
        {
            _arriving++;
            return new Arrival(this, _current);
        }
    }

    // Every write and ask that arrived answered, or given up on: what a check waits for before it reports.
    public Task SettledAsync()
    {
        lock (_gate)
        {
            return _arriving == 0 ? Task.CompletedTask : (_settled ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    private void Left()
    {
        TaskCompletionSource? settled = null;
        lock (_gate)
        {
            if (--_arriving == 0)
            {
                (settled, _settled) = (_settled, null);
            }
        }

        settled?.TrySetResult();
    }

    public sealed class Arrival(CheckWrites writes, ViewportWrites into) : IDisposable
    {
        private int _left;

        public void Wrote(AppWriteEntry? write)
        {
            if (write is not null)
            {
                into.Writes.Enqueue(write);
            }
        }

        public void AskWrote(CheckAskWrites? asked)
        {
            if (asked is not null)
            {
                into.AskWrites.Enqueue(asked);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0)
            {
                writes.Left();
            }
        }
    }

    // A write's answer as the check lists it: under 400 a write answered (mocked where the answer says so); 400 to
    // 499 with the tools' envelope a write refused, its code and message as the taxonomy reads them (the rate's 429
    // too); anything else null, no write but a failed request. What it wrote is what was asked: its paths, and a
    // run's words, never a file's content or an edit's text.
    public static AppWriteEntry? Read(string operation, int status, JsonObject? asked, string? answer)
    {
        var body = Parsed(answer);
        var refused = status is >= 400 and < 500 ? Envelope(body) : null;
        if (status >= 400 && refused is null)
        {
            return null;
        }

        return AppWriteEntry.Asked(operation, asked) with
        {
            ExitCode = operation == AppCalls.Operations.Run && refused is null ? AppWriteEntry.ExitCodeOf(body) : null,
            Mocked = refused is null && body is JsonObject answered && answered[WriteMock.MockedField] is JsonValue mocked
                     && mocked.TryGetValue<bool>(out var said) && said ? true : null,
            ErrorCode = refused?.ErrorCode,
            Message = refused?.Message
        };
    }

    // Null where the fields are not the envelope's types (FromEnvelope reads them as strings).
    private static ToolErrorResult? Envelope(JsonNode? body)
    {
        try
        {
            return ToolErrorResult.FromEnvelope(body);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    internal static JsonNode? Parsed(string? json)
    {
        try
        {
            return json is null ? null : JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}