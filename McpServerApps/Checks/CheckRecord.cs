using System.Collections.Concurrent;
using Domain.Apps;

namespace McpServerApps.Checks;

// What a check's page did, as this server took each call and answered it (PageCalls), never what the page was answered
// or says it holds: a write made around the library, or by a worker no page event sees, is here; one an app's own
// service worker made up, never forwarded, is not. Kept per viewport (Begin), each under the viewport it arrived in, in
// the order answered, and before it is answered, so a write the page has its answer to is here; held by the check's app
// session alone, which no page can open or name. It is the one record: the report and an assertion's `apps.writes()`
// both read it.
//
// What its page is mocked from is here too: whether each viewport's notifications are on, off at first, and the settings
// it reads and saves, from what the app says a check starts with (AppActions.SettingsFile). Those are listed nowhere:
// what a page saved, it reads back. refused is the kinds of call it is answered as a household that does not answer
// (CheckRefusals).
public sealed class CheckRecord
{
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<Arrival, Task> _answering = new();
    private readonly string? _settings;
    private readonly IReadOnlyList<string> _refused;
    private Viewport _current;

    public CheckRecord(string? settings = null, IReadOnlyList<string>? refused = null)
    {
        (_settings, _refused) = (settings, refused ?? []);
        _current = new Viewport(this, 0);
    }

    public bool Refuses(string kind) => _refused.Contains(kind, StringComparer.Ordinal);

    // The viewport opening now: what arrives from here on is its.
    public Viewport Begin()
    {
        lock (_gate)
        {
            return _current = new Viewport(this, _current.Ordinal + 1);
        }
    }

    // A call arriving, under the viewport open now until it is disposed of, answered or given up on. awaited: the
    // viewport's AnsweredAsync waits for it.
    internal Arrival Arrive(bool awaited)
    {
        lock (_gate)
        {
            return new Arrival(this, _current, awaited);
        }
    }

    // Every call that arrived answered, or given up on: what a check waits for before it reports.
    public Task SettledAsync() => Task.WhenAll(_answering.Values);

    // One viewport: what its page did, and what it is mocked from.
    public sealed class Viewport
    {
        private readonly CheckRecord _record;
        private readonly ConcurrentQueue<object> _kept = new();
        private readonly ConcurrentDictionary<(string Path, int Status), byte> _listed = new();
        private volatile string? _settings;

        internal Viewport(CheckRecord record, int ordinal) =>
            (_record, Ordinal, _settings) = (record, ordinal, record._settings);

        // Which of the check's viewports, in the order opened: what its calls a minute are counted under.
        public int Ordinal { get; }

        // Whether the page has its mocked notifications on.
        public volatile bool NotificationsOn;

        // What its page has of its viewer's settings now, as JSON.
        public string? Settings
        {
            get => _settings;
            set => _settings = value;
        }

        // The entries of one kind so far, by the report's own records.
        public IReadOnlyList<T> Listed<T>(int max) => [.. _kept.OfType<T>().Take(max)];

        // Whether what a call there was answered with that status is told by its entries, not as a request's.
        public bool Lists(string path, int status) => _listed.ContainsKey((path, status));

        // The awaited calls it is answering now, once each is kept or given up on; one arriving after this is asked is
        // not waited for.
        public Task AnsweredAsync() =>
            Task.WhenAll(_record._answering.Where(call => call.Key.Awaited && call.Key.Viewport == this).Select(call => call.Value));

        internal void Keep(object entry) => _kept.Enqueue(entry);

        internal void Keep(string path, int status, IReadOnlyList<object> entries)
        {
            foreach (var entry in entries)
            {
                Keep(entry);
            }

            _listed[(path, status)] = 0;
        }
    }

    public sealed class Arrival : IDisposable
    {
        private readonly CheckRecord _record;
        private readonly TaskCompletionSource _left = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Arrival(CheckRecord record, Viewport viewport, bool awaited)
        {
            (_record, Viewport, Awaited) = (record, viewport, awaited);
            record._answering[this] = _left.Task;
        }

        // The viewport it arrived in, however late it is answered.
        public Viewport Viewport { get; }

        internal bool Awaited { get; }

        public void Dispose()
        {
            _record._answering.TryRemove(this, out _);
            _left.TrySetResult();
        }
    }
}

// What one viewport wrote and did about notifications, as an assertion's `apps.writes()` answers it.
public sealed record ListedWrites(
    IReadOnlyList<AppWriteEntry> Writes, IReadOnlyList<CheckAskWrites> AskWrites,
    IReadOnlyList<AppNotificationEntry> Notifications);