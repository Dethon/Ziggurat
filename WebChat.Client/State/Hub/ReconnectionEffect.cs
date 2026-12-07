using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.SignalR;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Space;
using WebChat.Client.State.Topics;

namespace WebChat.Client.State.Hub;

public sealed class ReconnectionEffect : IDisposable
{
    private readonly IDisposable _subscription;
    private readonly Dispatcher _dispatcher;
    private readonly ITopicService _topicService;
    private readonly ILogger<ReconnectionEffect> _logger;

    public ReconnectionEffect(
        ConnectionStore connectionStore,
        TopicsStore topicsStore,
        SpaceStore spaceStore,
        IChatSessionService sessionService,
        IStreamResumeService streamResumeService,
        TopicStreams topicStreams,
        Dispatcher dispatcher,
        ITopicService topicService,
        ILogger<ReconnectionEffect> logger)
    {
        _dispatcher = dispatcher;
        _topicService = topicService;
        _logger = logger;

        _subscription = connectionStore.BecameLiveAgain.Subscribe(_ =>
        {
            var resumed = ResumeRepliesAwaitingTheirWire(topicStreams, streamResumeService);
            HandleReconnectedAsync(topicsStore, spaceStore, sessionService, streamResumeService, resumed)
                .LogFaults(logger, "became live again");
        });
    }

    // A reply whose wire was lost is still shown in flight, and each is asked about by name, at once:
    // the page below reports only replies still running, so one that ended meanwhile would be shown
    // running for good, and one on a row past the first page is not on it either. Detached, as every
    // resume is. Answers which topics those were.
    private IReadOnlySet<string> ResumeRepliesAwaitingTheirWire(
        TopicStreams topicStreams, IStreamResumeService streamResumeService)
    {
        var waiting = topicStreams.AwaitingTheirWire;
        waiting.ToList().ForEach(topic =>
            streamResumeService.TryResumeStreamAsync(topic).LogFaults(_logger, "stream resume"));
        return waiting.Select(topic => topic.TopicId).ToHashSet();
    }

    private async Task HandleReconnectedAsync(
        TopicsStore topicsStore,
        SpaceStore spaceStore,
        IChatSessionService sessionService,
        IStreamResumeService streamResumeService,
        IReadOnlySet<string> resumedAfterALostWire)
    {
        // Re-fetch topics from server to pick up changes made while disconnected. Whichever
        // range the state says is showing — ordinary, archived or a search — is the one caught
        // up: the person's toggle and query survive the interruption, so rows from another
        // range would sit under a label that says otherwise.
        var range = TopicRange.Of(topicsStore.State, spaceStore.State.CurrentSlug);
        if (range is not null)
        {
            // The first page, not everything that was held. A bump that happened while the
            // client was not live is covered by exactly this: paging only ever fetches
            // backwards, so becoming live starts the list again from the top.
            var firstPage = await range.FetchPageAsync(_topicService, cursor: null);

            // Catch-up can land in the next interruption. Storing a not-live answer would
            // empty the sidebar the recovery exists to refill. Nor is it stored once the person has
            // turned to another list (the archive, a search, another person's): that list asks for
            // its own rows, and these would sit under it.
            if (firstPage.IsLive && range == TopicRange.Of(topicsStore.State, spaceStore.State.CurrentSlug))
            {
                var topics = firstPage.Value!.Topics.Select(StoredTopic.FromMetadata).ToList();
                _dispatcher.Dispatch(new TopicsLoaded(topics, firstPage.Value.NextCursor));

                // The page says which replies are in flight, so recovery resumes those and asks
                // about nothing else.
                TopicPageStreams.ResumeReported(
                    topics, firstPage.Value.LiveTopicIds, streamResumeService, _logger);
            }
        }

        var currentState = topicsStore.State;

        var tasks = new List<Task>();

        if (currentState.SelectedTopicId is not null)
        {
            // The catch-up above collapsed the list to its first page, which a deep-scrolled
            // open topic is not on. The row is preferred for freshness, but the session restart
            // belongs to the selection: the model held since it was picked still carries the
            // agent, chat and thread it needs.
            var selectedTopic = currentState.Find(currentState.SelectedTopicId);

            if (selectedTopic is not null)
            {
                tasks.Add(ReloadTopicHistoryAsync(
                    selectedTopic, drawn: !resumedAfterALostWire.Contains(selectedTopic.TopicId)));
                tasks.Add(sessionService.StartSessionAsync(selectedTopic));
            }
        }

        await Task.WhenAll(tasks);
    }

    // drawn: false for a topic whose reply was resumed after a lost wire. That resume reads the
    // conversation itself and draws the running reply over it in one step; drawn here as well, after it,
    // the history alone would take the running reply's steps off the page. It is still read, for the
    // refusal that closes a topic this connection may no longer see.
    private async Task ReloadTopicHistoryAsync(StoredTopic topic, bool drawn)
    {
        HubResult<IReadOnlyList<ChatHistoryMessage>> history;
        try
        {
            history = await _topicService.GetHistoryAsync(topic.AgentId, topic.ChatId, topic.ThreadId);
        }
        catch (HubException refused) when (refused.Message.Contains(TopicRefusals.NoSuchConversation, StringComparison.Ordinal))
        {
            // The renewed connection may not see it any more — a sees-all grant withdrawn, its owner
            // made it private, somebody deleted it — and what this page already showed of it must not
            // stay on screen as if it still did: it is closed as a delete closes it.
            _dispatcher.Dispatch(new TopicRemoved(topic.TopicId));
            return;
        }

        if (!history.IsLive || !drawn)
        {
            return;
        }

        var messages = history.Value!.Select(h => h.ToChatMessageModel()).ToList();
        _dispatcher.Dispatch(new MessagesLoaded(topic.TopicId, messages));
    }

    public void Dispose()
    {
        _subscription.Dispose();
    }
}