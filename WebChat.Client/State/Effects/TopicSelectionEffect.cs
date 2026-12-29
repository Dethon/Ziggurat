using System.Reactive.Disposables;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;
using WebChat.Client.State.Visits;

namespace WebChat.Client.State.Effects;

public sealed class TopicSelectionEffect : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly TopicsStore _topicsStore;
    private readonly MessagesStore _messagesStore;
    private readonly IChatSessionService _sessionService;
    private readonly ITopicService _topicService;
    private readonly IStreamResumeService _streamResumeService;
    private readonly ConversationReads _reads;
    private readonly ILastVisitStorage _lastVisit;
    private readonly IChatLiveConnection _liveConnection;
    private readonly IPageVisibility _pageVisibility;
    private readonly ILogger<TopicSelectionEffect> _logger;
    private readonly IDisposable _registrations;

    public TopicSelectionEffect(
        Dispatcher dispatcher,
        TopicsStore topicsStore,
        MessagesStore messagesStore,
        IChatSessionService sessionService,
        ITopicService topicService,
        IStreamResumeService streamResumeService,
        ConversationReads reads,
        ILastVisitStorage lastVisit,
        IChatLiveConnection liveConnection,
        IPageVisibility pageVisibility,
        ConnectionStore connectionStore,
        ILogger<TopicSelectionEffect> logger)
    {
        _dispatcher = dispatcher;
        _topicsStore = topicsStore;
        _messagesStore = messagesStore;
        _sessionService = sessionService;
        _topicService = topicService;
        _streamResumeService = streamResumeService;
        _reads = reads;
        _lastVisit = lastVisit;
        _liveConnection = liveConnection;
        _pageVisibility = pageVisibility;
        _logger = logger;

        // A side chat is opened as a conversation is, by itself or with the one it is beside.
        // A conversation is read by a page that is looked at. One on screen that nobody was looking at is
        // read as the page is seen again, and one a phone woke on, which opens nothing, as its connection
        // comes back: the hub was told nothing while the page was away.
        _registrations = new CompositeDisposable(
            dispatcher.RegisterHandler<SelectTopic>(action =>
            {
                if (action.TopicId is not null)
                {
                    _topicsStore.State.OnScreen.ToList().ForEach(
                        topic => HandleSelectTopicAsync(topic).LogFaults(_logger, nameof(SelectTopic)));
                }
            }),
            dispatcher.RegisterHandler<OpenSideChat>(action =>
            {
                if (_topicsStore.State.IsOnScreen(action.SideChatId))
                {
                    HandleSelectTopicAsync(action.SideChatId).LogFaults(_logger, nameof(OpenSideChat));
                }
            }),
            dispatcher.RegisterHandler<PageVisible>(_ => ReadWhatIsOnScreen(nameof(PageVisible))),
            connectionStore.BecameLiveAgain.Subscribe(
                _ => ReadWhatIsOnScreen(nameof(ConnectionStore.BecameLiveAgain))));
    }

    private void ReadWhatIsOnScreen(string because) =>
        _topicsStore.State.OnScreen.Select(_topicsStore.State.Find).OfType<StoredTopic>().ToList().ForEach(
            topic => MarkTopicAsReadAsync(topic).LogFaults(_logger, because));

    public async Task HandleSelectTopicAsync(string topicId)
    {
        var topic = _topicsStore.State.Find(topicId);
        if (topic is null)
        {
            return;
        }

        // Messages drawn from the device's copy are not the hub's: the topic is opened as one never opened.
        if (!_messagesStore.State.For(topicId).IsHeld)
        {
            await DrawWhatWasKeptAsync(topicId);

            // Tapped while the connection is being made or rebuilt, the conversation waits that out
            // once rather than being refused for an interruption about to end.
            var session = await OpenAsync(topic);
            if (session == SessionStart.NotLive && await _liveConnection.EnsureLiveAsync())
            {
                session = await OpenAsync(topic);
            }

            // The user tapped this conversation, so a session that could not be started says so
            // once (ADR-0004). Carrying on would open a thread with no history and no session
            // behind it — a blank conversation that answers nothing typed into it. One drawn from
            // the device's copy says nothing: it is on screen, and the connection coming back reads
            // it again (OpenTopicEffect on a first load, ReconnectionEffect after).
            if (session == SessionStart.NotLive)
            {
                if (!IsTheKeptCopy(topicId))
                {
                    _dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
                }

                return;
            }
        }

        // Detached on purpose: a resumed stream is long-lived, so awaiting it would mean awaiting the
        // conversation. Ahead of the read mark, whose round trip nothing on screen waits for.
        _streamResumeService.TryResumeStreamAsync(topic).LogFaults(_logger, "stream resume");

        await MarkTopicAsReadAsync(topic);
    }

    // The history is asked for with the session, which the hub, answering a connection's calls in turn, has
    // started by the time it reads it.
    //
    // With nothing on screen the history is drawn as soon as it is read. The device's copy stays where it is
    // instead, for the resume that follows to replace once with the conversation and the reply it is running:
    // the history holds nothing of a turn still running, and drawn alone it took the question and the reply
    // off the page until the resume had asked what was in flight.
    private async Task<SessionStart> OpenAsync(StoredTopic topic)
    {
        var starting = _sessionService.StartSessionAsync(topic);
        var reading = IsTheKeptCopy(topic.TopicId) ? Task.CompletedTask : _reads.OpenedAsync(topic);
        var session = await starting;
        if (session != SessionStart.NotLive)
        {
            await reading;
        }

        return session;
    }

    private bool IsTheKeptCopy(string topicId) => _messagesStore.State.For(topicId).IsTheDevicesCopy;

    private async Task DrawWhatWasKeptAsync(string topicId)
    {
        if (_messagesStore.State.For(topicId).IsDrawn
            || LastVisitJson.ReadConversation(await _lastVisit.ReadAsync(KeptConversation.KeyOf(topicId))) is not { } kept)
        {
            return;
        }

        _dispatcher.Dispatch(new ConversationRestored(topicId, kept.Messages));
    }

    // Opened where nobody is looking (a tab restored behind another), it is not read yet.
    private async Task MarkTopicAsReadAsync(StoredTopic topic)
    {
        if (!await _pageVisibility.IsHiddenAsync())
        {
            await TopicReadState.MarkReadAsync(topic, _dispatcher, _topicService);
        }
    }

    public void Dispose()
    {
        _registrations.Dispose();
    }
}