using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Tools;
using Domain.Tools.FileSystem;

namespace McpServerApps.Checks;

// What a check's page did that outlasts it: what it did about notifications, as this server mocked or refused it
// (NotificationRequests), in the same record on the same terms as what it wrote.
//
// What a check's page wrote, as this server forwarded it and answered it (AppPages.CallAsync), and what each of its
// asks' turns wrote nowhere (AgentAsks) — never what the page was answered or says it holds: a write made around the
// library, or by a worker no page event sees, is here; one an app's own service worker made up, never forwarded, is
// not. Kept per viewport (Begin), each under the viewport it arrived in, in the order answered, and before it is
// answered, so a write the page has its answer to is here; held by the check's app session alone, which no page can
// open or name. It is the one record: the report and an assertion's `apps.writes()` both read Listed.
//
// The settings its page reads and saves are each viewport's own too, from what the app says a check starts with
// (AppActions.SettingsFile), and are listed nowhere: what a page saved, it reads back.
public sealed class CheckWrites(string? settings = null)
{
    private readonly Lock _gate = new();
    private ViewportWrites _current = new(0, settings);
    private int _viewports;
    private int _arriving;
    private TaskCompletionSource? _settled;

    // The writes of one viewport, and the writes still being answered there.
    public sealed class ViewportWrites(int ordinal, string? settings)
    {
        // Which of the check's viewports, in the order opened: what its writes a minute are counted under.
        public int Ordinal { get; } = ordinal;

        private readonly ConcurrentQueue<AppWriteEntry> _writes = new();
        private readonly ConcurrentQueue<CheckAskWrites> _askWrites = new();
        private readonly ConcurrentQueue<AppNotificationEntry> _notifications = new();
        private readonly ConcurrentDictionary<Arrival, Task> _answering = new();

        // Whether the page has its mocked notifications on: each viewport starts with them off.
        public volatile bool NotificationsOn;

        // What its page has of its viewer's settings now, as JSON.
        private volatile string? _settings = settings;

        public string? Settings
        {
            get => _settings;
            set => _settings = value;
        }

        // What the viewport wrote so far, as a check lists it: the report's `writes`, `askWrites` and
        // `notifications`.
        public ListedWrites Listed(int max) =>
            new([.. _writes.Take(max)], [.. _askWrites.Take(max)], [.. _notifications.Take(max)]);

        // The writes this viewport is answering now (never its asks, which may take a turn's length), once each is kept
        // or given up on; one arriving after it is asked is not waited for.
        public Task AnsweredAsync() => Task.WhenAll(_answering.Values);

        internal void Wrote(AppWriteEntry write) => _writes.Enqueue(write);

        internal void AskWrote(CheckAskWrites asked) => _askWrites.Enqueue(asked);

        internal void Notified(AppNotificationEntry notification) => _notifications.Enqueue(notification);

        internal void Answering(Arrival write, Task answered) => _answering[write] = answered;

        internal void Answered(Arrival write) => _answering.TryRemove(write, out _);
    }

    // The viewport opening now: what arrives from here on is its.
    public ViewportWrites Begin()
    {
        lock (_gate)
        {
            return _current = new ViewportWrites(++_viewports, settings);
        }
    }

    // Whether the viewport open now has its mocked notifications on.
    public bool NotificationsOn
    {
        get
        {
            lock (_gate)
            {
                return _current.NotificationsOn;
            }
        }
    }

    // What the viewport open now has of its viewer's settings.
    public string? Settings
    {
        get
        {
            lock (_gate)
            {
                return _current.Settings;
            }
        }
    }

    // A change arriving (a write, a word about notifications, settings saved): what it comes to is kept under the
    // viewport it arrived in, and the viewport waits on it until it is answered.
    public Arrival ArriveChange() => Arrive(write: true);

    // An ask arriving: what its turn wrote is kept under the viewport it arrived in, once answered.
    public Arrival ArriveAsk() => Arrive(write: false);

    private Arrival Arrive(bool write)
    {
        lock (_gate)
        {
            _arriving++;
            return new Arrival(this, _current, write);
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

    public sealed class Arrival : IDisposable
    {
        private readonly CheckWrites _writes;
        private readonly ViewportWrites _into;
        private readonly TaskCompletionSource? _answered;
        private int _left;

        // The viewport it arrived in.
        public int Viewport => _into.Ordinal;

        internal Arrival(CheckWrites writes, ViewportWrites into, bool write)
        {
            (_writes, _into) = (writes, into);
            if (write)
            {
                _answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                into.Answering(this, _answered.Task);
            }
        }

        // Kept before the page is answered; the viewport waits on the write no longer.
        public void Wrote(AppWriteEntry? write)
        {
            if (write is not null)
            {
                _into.Wrote(write);
            }

            Recorded();
        }

        // Whether the viewport it arrived in has its mocked notifications on.
        public bool NotificationsOn
        {
            get => _into.NotificationsOn;
            set => _into.NotificationsOn = value;
        }

        // What the viewport it arrived in has of its viewer's settings.
        public string? Settings
        {
            set => _into.Settings = value;
        }

        // Kept before the page is answered, as a write is.
        public void Notified(AppNotificationEntry notification)
        {
            _into.Notified(notification);
            Recorded();
        }

        public void AskWrote(CheckAskWrites? asked)
        {
            if (asked is not null)
            {
                _into.AskWrote(asked);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) != 0)
            {
                return;
            }

            Recorded();
            _writes.Left();
        }

        private void Recorded()
        {
            if (_answered is not null)
            {
                _into.Answered(this);
                _answered.TrySetResult();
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
        var refused = Refusal(status, body);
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

    // Whether a write's answer is one Read lists refused, a page's to handle: what the harness reads of the answer the
    // page was given (its console line dropped), never what was written.
    public static bool IsRefusal(int status, string? answer) => Refusal(status, Parsed(answer)) is not null;

    private static ToolErrorResult? Refusal(int status, JsonNode? body) => status is >= 400 and < 500 ? Envelope(body) : null;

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

    private static JsonNode? Parsed(string? json)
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

// What one viewport wrote and did about notifications, as the report lists it under `writes`, `askWrites` and
// `notifications` and an assertion's `apps.writes()` answers it.
public sealed record ListedWrites(
    IReadOnlyList<AppWriteEntry> Writes, IReadOnlyList<CheckAskWrites> AskWrites,
    IReadOnlyList<AppNotificationEntry> Notifications);