using System.Reactive.Disposables;
using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Pipeline;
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
    private readonly IMessagePipeline _pipeline;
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
        IMessagePipeline pipeline,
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
        _pipeline = pipeline;
        _lastVisit = lastVisit;
        _liveConnection = liveConnection;
        _pageVisibility = pageVisibility;
        _logger = logger;

        // A conversation is read by a page that is looked at. One on screen that nobody was looking at is
        // read as the page is seen again, and one a phone woke on, which opens nothing, as its connection
        // comes back: the hub was told nothing while the page was away.
        _registrations = new CompositeDisposable(
            dispatcher.RegisterHandler<SelectTopic>(action =>
            {
                if (action.TopicId is not null)
                {
                    HandleSelectTopicAsync(action.TopicId).LogFaults(_logger, nameof(SelectTopic));
                }
            }),
            dispatcher.RegisterHandler<PageVisible>(_ => ReadTheConversationOnScreen(nameof(PageVisible))),
            connectionStore.BecameLiveAgain.Subscribe(
                _ => ReadTheConversationOnScreen(nameof(ConnectionStore.BecameLiveAgain))));
    }

    private void ReadTheConversationOnScreen(string because)
    {
        if (_topicsStore.State.SelectedTopicId is { } onScreen && _topicsStore.State.Find(onScreen) is { } topic)
        {
            MarkTopicAsReadAsync(topic).LogFaults(_logger, because);
        }
    }

    public async Task HandleSelectTopicAsync(string topicId)
    {
        var topic = _topicsStore.State.Find(topicId);
        if (topic is null)
        {
            return;
        }

        // Messages drawn from the device's copy are not the hub's: the topic is read as one never opened.
        var hasMessages = _messagesStore.State.MessagesByTopic.ContainsKey(topicId)
                          && !_messagesStore.State.RestoredTopics.Contains(topicId);
        if (!hasMessages)
        {
            await DrawWhatWasKeptAsync(topicId);

            // Tapped while the connection is being made or rebuilt, the conversation waits that out
            // once rather than being refused for an interruption about to end.
            var session = await _sessionService.StartSessionAsync(topic);
            if (!session.IsLive && await _liveConnection.EnsureLiveAsync())
            {
                session = await _sessionService.StartSessionAsync(topic);
            }

            // The user tapped this conversation, so a session that could not be started says so
            // once (ADR-0004). Carrying on would open a thread with no history and no session
            // behind it — a blank conversation that answers nothing typed into it. One drawn from
            // the device's copy says nothing: it is on screen, and the connection coming back reads
            // it again (OpenTopicEffect on a first load, ReconnectionEffect after).
            if (!session.IsLive)
            {
                if (!_messagesStore.State.RestoredTopics.Contains(topicId))
                {
                    _dispatcher.Dispatch(new ShowError(NotLiveToast.Message));
                }

                return;
            }

            HubResult<IReadOnlyList<ChatHistoryMessage>> history;
            try
            {
                history = await _topicService.GetHistoryAsync(topic.AgentId, topic.ChatId, topic.ThreadId);
            }
            catch (HubException refused) when (
                refused.Message.Contains(TopicRefusals.NoSuchConversation, StringComparison.Ordinal)
                && _messagesStore.State.RestoredTopics.Contains(topicId))
            {
                // Deleted, or no longer this person's to see, since the device kept it: what it kept is
                // not left on screen as if the conversation were still there. It is the hub that says so:
                // the list it answers first is one page, and holds neither every conversation nor this one
                // for certain.
                _dispatcher.Dispatch(new TopicRemoved(topicId));
                _dispatcher.Dispatch(new ClearMessages(topicId));
                return;
            }

            // Re-check after async work - SendMessageEffect might have added messages. The device's
            // copy is replaced whatever was drawn onto it since, as that is what this read was for: a
            // send reads the hub's before it draws its message (SendMessageEffect), so none is on it.
            var currentMessages = _messagesStore.State.MessagesByTopic.GetValueOrDefault(topicId, []);
            var isTheKeptCopy = _messagesStore.State.RestoredTopics.Contains(topicId);
            if (history.IsLive && (currentMessages.Count == 0 || isTheKeptCopy))
            {
                _pipeline.LoadHistory(topicId, history.Value!);
            }
        }

        await MarkTopicAsReadAsync(topic);

        // Detached on purpose: a resumed stream is long-lived, so awaiting it would mean
        // awaiting the conversation.
        _streamResumeService.TryResumeStreamAsync(topic).LogFaults(_logger, "stream resume");
    }

    private async Task DrawWhatWasKeptAsync(string topicId)
    {
        if (_messagesStore.State.MessagesByTopic.ContainsKey(topicId)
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