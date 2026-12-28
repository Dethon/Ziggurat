using System.Reactive.Linq;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Space;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Topics;
using WebChat.Client.State.UserIdentity;
using WebChat.Client.State.Visits;

namespace WebChat.Client.State.Effects;

// The app opened again draws what it showed last time, at once, and the hub's answers replace it as
// they arrive: an installed app on a phone starts cold many times a day, and until now each start
// showed an empty page for as long as the connection, the catalog and the list took to come.
//
// What is kept is one person's, and the device may change hands: the storage names its owner, anybody
// else signing in finds it emptied, and a connection refused for who the person is empties it too.
// The accounts service's sign-in page deletes it as well (its SignedOutScript), which is what covers a
// sign-out, since that happens on a page that is not this app.
public sealed class LastVisitEffect : IDisposable
{
    // How long the page's state sits still before it is written: a first load changes it a dozen
    // times in a second, and each write is a serialization of the whole list.
    public static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(1);

    public const string OwnerKey = "owner";

    // More rows than a phone shows before the hub's own page arrives; the rest is the hub's to page.
    private const int TopicsKept = 50;

    private readonly Dispatcher _dispatcher;
    private readonly TopicsStore _topics;
    private readonly MessagesStore _messages;
    private readonly StreamingStore _streaming;
    private readonly TopicStreams _topicStreams;
    private readonly SpaceStore _space;
    private readonly UserIdentityStore _identity;
    private readonly ConnectionStore _connection;
    private readonly ILastVisitStorage _storage;
    private readonly IOpenTopicMemory _memory;
    private readonly ILaunchLink _launch;
    private readonly IPageReload _page;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<LastVisitEffect> _logger;
    private readonly List<IDisposable> _registrations;
    private readonly Lock _gate = new();
    private ITimer? _saving;
    private SignedInPerson? _restoredFor;
    private bool _ownerSettled;
    private string? _visitWritten;
    private string? _screenKeptOf;
    private Shown? _conversationWritten;
    private bool _disposed;

    public LastVisitEffect(
        Dispatcher dispatcher,
        TopicsStore topics,
        MessagesStore messages,
        StreamingStore streaming,
        TopicStreams topicStreams,
        SpaceStore space,
        UserIdentityStore identity,
        ConnectionStore connection,
        ILastVisitStorage storage,
        IOpenTopicMemory memory,
        ILaunchLink launch,
        IPageReload page,
        TimeProvider timeProvider,
        ILogger<LastVisitEffect> logger)
    {
        _dispatcher = dispatcher;
        _topics = topics;
        _messages = messages;
        _streaming = streaming;
        _topicStreams = topicStreams;
        _space = space;
        _identity = identity;
        _connection = connection;
        _storage = storage;
        _memory = memory;
        _launch = launch;
        _page = page;
        _timeProvider = timeProvider;
        _logger = logger;

        _registrations =
        [
            dispatcher.RegisterHandler<SignedIn>(action => SettleOwnerAsync(action.Person).LogFaults(logger, nameof(SignedIn))),
            dispatcher.RegisterHandler<HubSessionRefused>(
                _ => _storage.ClearAsync().AsTask().LogFaults(logger, nameof(HubSessionRefused))),

            // The reply read a moment before the app was left is the one to open on, and the page may
            // not live to the end of the wait.
            dispatcher.RegisterHandler<PageHidden>(_ => SaveAsync().LogFaults(logger, nameof(PageHidden))),

            // Any of them changing may be something to keep; what is kept is decided when it is written.
            Observable.Merge(
                    topics.StateObservable.Select(_ => 0),
                    messages.StateObservable.Select(_ => 0),
                    streaming.StateObservable.Select(_ => 0),
                    space.StateObservable.Select(_ => 0))
                .Subscribe(_ => SaveSoon())
        ];
    }

    // The first load's to call, which asks the hub nothing until this is over (InitializationEffect).
    public async Task RestoreAsync()
    {
        try
        {
            await DrawLastVisitAsync();
        }
        finally
        {
            // Whatever was drawn, the app is what is on screen from here.
            await _storage.HandOverAsync();
        }
    }

    private async Task DrawLastVisitAsync()
    {
        var slug = _space.State.CurrentSlug;
        if (LastVisitJson.ReadVisit(await _storage.ReadAsync(LastVisit.KeyOf(slug))) is not { } visit || visit.Slug != slug)
        {
            return;
        }

        // An address naming a conversation (a notification tapped) is what the person asked to see: the
        // list is drawn and no other conversation is opened ahead of it.
        var openTopicId = _launch.Topic is not null
            ? null
            : await _memory.RecallAsync(slug) ?? visit.OpenTopicId;
        // One the device holds no copy of (the page was reloaded a moment after opening it) is still the one open.
        var shown = visit.Topics.FirstOrDefault(t => t.TopicId == openTopicId)?.TopicId;
        var open = shown is null
            ? null
            : LastVisitJson.ReadConversation(await _storage.ReadAsync(KeptConversation.KeyOf(shown)));

        // The reads above took a moment, and may have taken longer than the first load waits for them: the hub
        // has answered since, or the accounts service named somebody else.
        if (_topics.State.Agents.Count > 0
            || _identity.State.SignedIn is { } live && !SamePerson(live, visit.Person))
        {
            return;
        }

        _restoredFor = visit.Person;
        _dispatcher.Dispatch(new LastVisitRestored(visit with { OpenTopicId = shown }, open));

        // A reply left half-written is drawn in flight, not as one that ended there: whether it still runs
        // is the hub's to say, and until it does the page shows what the person left.
        if (open is { Running: true } && _topics.State.Find(open.TopicId) is { } topic)
        {
            _topicStreams.ShowAwaitingItsWire(topic);
        }
    }

    // The accounts service said who this is. Storage that is somebody else's is emptied before anything
    // of this person's is written beside it, and a page that already drew it starts over.
    private async Task SettleOwnerAsync(SignedInPerson person)
    {
        if (_restoredFor is { } restored && !SamePerson(restored, person))
        {
            await _storage.ClearAsync();
            _page.Reload();
            return;
        }

        var mine = $"{person.TenantId}/{person.UserId}";
        var owner = await _storage.ReadAsync(OwnerKey);
        if (owner != mine)
        {
            if (owner is not null)
            {
                await _storage.ClearAsync();
            }

            await _storage.WriteAsync(OwnerKey, mine);
        }

        _ownerSettled = true;
        SaveSoon();
    }

    private static bool SamePerson(SignedInPerson one, SignedInPerson other) =>
        one.UserId == other.UserId && one.TenantId == other.TenantId;

    private void SaveSoon()
    {
        lock (_gate)
        {
            if (_disposed || _saving is not null)
            {
                return;
            }

            _saving = _timeProvider.CreateTimer(
                _ => SaveAsync().LogFaults(_logger, "keeping the visit"), null, SaveDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private async Task SaveAsync()
    {
        lock (_gate)
        {
            _saving?.Dispose();
            _saving = null;
        }

        // Only what the hub said, and only once the storage is known to be this person's: before the
        // connection is live the page holds nothing, or the last visit itself.
        if (!_ownerSettled || _connection.State.Epoch == 0)
        {
            return;
        }

        if (Visit() is { } visit && LastVisitJson.Write(visit) is var json && json != _visitWritten)
        {
            await _storage.WriteAsync(LastVisit.KeyOf(visit.Slug), json);
            _visitWritten = json;
        }

        if (Visit() is { } shown && shown.Slug != _screenKeptOf)
        {
            await _storage.KeepScreenOfAsync(shown.Slug);
            _screenKeptOf = shown.Slug;
        }

        if (OpenConversation() is { } open && open != _conversationWritten)
        {
            await _storage.WriteAsync(KeptConversation.KeyOf(open.TopicId), LastVisitJson.Write(open.ToKeep()));
            _conversationWritten = open;
        }
    }

    // The ordinary list of the agent shown, or nothing: a search's answers and the archive are what
    // the person was looking at for a moment, not where the app opens.
    private LastVisit? Visit()
    {
        var topics = _topics.State;
        var space = _space.State;
        if (_identity.State.SignedIn is not { } person || !space.Named || topics.IsLoading
            || topics.SelectedAgentId is not { } agentId || topics.Agents.Count == 0
            || topics.ShowingArchived || !string.IsNullOrWhiteSpace(topics.SearchQuery))
        {
            return null;
        }

        // The open conversation opens again only off its topic, which may stand past the rows read so far.
        var rows = topics.Paging.Listed.Where(t => t.AgentId == agentId).Take(TopicsKept).ToList();
        var open = topics.Topics.Where(t => t.TopicId == topics.SelectedTopicId && t.AgentId == agentId);
        return new LastVisit(
            LastVisit.CurrentVersion, person, space.CurrentSlug, space.SpaceName, space.AccentColor, space.DefaultAgent,
            space.Switcher, topics.Agents, agentId, topics.Filter,
            rows.UnionBy(open, t => t.TopicId).Select(t => t.ToMetadata()).ToList(),
            topics.SelectedTopicId);
    }

    // The open conversation as the hub gave it, never the device's own copy written back over itself.
    private Shown? OpenConversation()
    {
        var messages = _messages.State;
        var streaming = _streaming.State;
        return _topics.State.SelectedTopicId is { } topicId
               && !messages.RestoredTopics.Contains(topicId)
               && messages.MessagesByTopic.TryGetValue(topicId, out var shown)
            ? new Shown(
                topicId, shown, streaming.StreamingByTopic.GetValueOrDefault(topicId),
                streaming.StreamingTopics.Contains(topicId))
            : null;
    }

    // The open conversation's own messages, and the reply being written beside them. Compared by what the
    // stores hold, so a conversation that has not changed is not written again.
    private sealed record Shown(
        string TopicId, IReadOnlyList<ChatMessageModel> Messages, StreamingContent? Writing, bool Running)
    {
        public KeptConversation ToKeep() => new(
            LastVisit.CurrentVersion, TopicId,
            Running && Writing?.NotYetIn(Messages) is { } live ? [.. Messages, live] : Messages,
            Running);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _saving?.Dispose();
            _saving = null;
        }

        _registrations.ForEach(registration => registration.Dispose());
    }
}