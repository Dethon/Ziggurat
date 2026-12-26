using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State.Connection;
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
            // What the page shows is as old as the interruption, so it is asked about at once, ahead of the
            // list: the open conversation, whether or not it shows a reply in flight, and every reply that
            // is. The history alone is never drawn over the open one: it lacks a turn still running.
            if (topicsStore.State.SelectedTopic is { } open)
            {
                streamResumeService.TryResumeStreamAsync(open, wasAway: true).LogFaults(logger, "stream resume");
            }

            TopicPageStreams.ResumeAwaitingTheirWire(topicStreams, streamResumeService, logger);
            HandleReconnectedAsync(topicsStore, spaceStore, sessionService, streamResumeService)
                .LogFaults(logger, "became live again");
        });
    }

    private async Task HandleReconnectedAsync(
        TopicsStore topicsStore,
        SpaceStore spaceStore,
        IChatSessionService sessionService,
        IStreamResumeService streamResumeService)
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
            var asked = topicsStore.State.Removals;
            var firstPage = await range.FetchPageAsync(_topicService, cursor: null);

            // Catch-up can land in the next interruption. Storing a not-live answer would
            // empty the sidebar the recovery exists to refill. Nor is it stored once the person has
            // turned to another list (the archive, a search, another person's): that list asks for
            // its own rows, and these would sit under it.
            if (firstPage.IsLive && range == TopicRange.Of(topicsStore.State, spaceStore.State.CurrentSlug))
            {
                var topics = topicsStore.State.Removals.LeaveOf(firstPage.Value!, asked);
                _dispatcher.Dispatch(new TopicsLoaded(topics, firstPage.Value!.NextCursor));

                // The page says which replies are in flight, so recovery resumes those and asks
                // about nothing else.
                TopicPageStreams.ResumeReported(
                    topics, firstPage.Value.LiveTopicIds, streamResumeService, _logger);
            }
        }

        // The catch-up above collapsed the list to its first page, which a deep-scrolled open topic is
        // not on. The row is preferred for freshness, but the session restart belongs to the selection:
        // the model held since it was picked still carries the agent, chat and thread it needs.
        var selected = topicsStore.State.SelectedTopicId is { } topicId ? topicsStore.State.Find(topicId) : null;
        if (selected is not null)
        {
            await sessionService.StartSessionAsync(selected);
        }
    }

    public void Dispose()
    {
        _subscription.Dispose();
    }
}