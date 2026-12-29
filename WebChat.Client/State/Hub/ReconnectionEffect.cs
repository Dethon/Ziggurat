using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Topics;

namespace WebChat.Client.State.Hub;

public sealed class ReconnectionEffect : IDisposable
{
    private readonly IDisposable _subscription;

    public ReconnectionEffect(
        ConnectionStore connectionStore,
        TopicsStore topicsStore,
        IChatSessionService sessionService,
        IStreamResumeService streamResumeService,
        TopicStreams topicStreams,
        TopicListReader list,
        ILogger<ReconnectionEffect> logger)
    {
        _subscription = connectionStore.BecameLiveAgain.Subscribe(_ =>
        {
            // What the page shows is as old as the interruption, so it is asked about at once, ahead of the
            // list: the open conversation and the side chat beside it, whether or not they show a reply in
            // flight, and every reply that is. The history alone is never drawn over an open one: it lacks a
            // turn still running.
            new[] { topicsStore.State.SelectedTopic, topicsStore.State.OpenSideChat }.OfType<StoredTopic>().ToList().ForEach(
                open => streamResumeService.TryResumeStreamAsync(open, wasAway: true).LogFaults(logger, "stream resume"));

            TopicPageStreams.ResumeAwaitingTheirWire(topicStreams, streamResumeService, logger);
            CatchUpAsync(topicsStore, sessionService, list).LogFaults(logger, "became live again");
        });
    }

    private static async Task CatchUpAsync(
        TopicsStore topicsStore, IChatSessionService sessionService, TopicListReader list)
    {
        // The first page, not everything that was held. A bump that happened while the client was not live is
        // covered by exactly this: paging only ever fetches backwards, so becoming live starts the list again
        // from the top. The list is whichever one the person was reading: their toggle and query survive the
        // interruption.
        await list.ReadFromTopAsync();

        // The catch-up above collapsed the list to its first page, which a deep-scrolled open topic is
        // not on. The row is preferred for freshness, but the session restart belongs to the selection:
        // the model held since it was picked still carries the agent, chat and thread it needs.
        await Task.WhenAll(topicsStore.State.OnScreen.Select(topicsStore.State.Find).OfType<StoredTopic>()
            .Select(sessionService.StartSessionAsync));
    }

    public void Dispose()
    {
        _subscription.Dispose();
    }
}