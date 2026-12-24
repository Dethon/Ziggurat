using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;

namespace WebChat.Client.State.Topics;

// Resuming exactly the replies a page said were in flight. Every path that loads a page goes
// through here, so none of them can go back to asking about each topic in turn.
public static class TopicPageStreams
{
    public static void ResumeReported(
        IReadOnlyList<StoredTopic> topics,
        IReadOnlyList<string>? liveTopicIds,
        IStreamResumeService streamResumeService,
        ILogger logger)
    {
        if (liveTopicIds is not { Count: > 0 })
        {
            return;
        }

        var live = liveTopicIds.ToHashSet();

        // Detached on purpose: a resumed stream is long-lived, so awaiting one would mean
        // awaiting the conversation it belongs to.
        topics
            .Where(t => live.Contains(t.TopicId))
            .ToList()
            .ForEach(t => streamResumeService.TryResumeStreamAsync(t).LogFaults(logger, "stream resume"));
    }

    // A reply waiting for its wire (lost, or drawn from the device's copy) is still shown in flight, and
    // each is asked about by name: a page reports only replies still running, so one that ended meanwhile
    // would be shown running for good, and one on a row past the first page is not on it either. Detached,
    // as every resume is.
    public static void ResumeAwaitingTheirWire(
        TopicStreams topicStreams, IStreamResumeService streamResumeService, ILogger logger) =>
        topicStreams.AwaitingTheirWire.ToList().ForEach(topic =>
            streamResumeService.TryResumeStreamAsync(topic).LogFaults(logger, "stream resume"));
}