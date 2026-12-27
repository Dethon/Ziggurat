using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Topics;

namespace WebChat.Client.State.Effects;

public sealed class StreamResumeEffect : IDisposable
{
    private readonly IStreamResumeService _streamResumeService;
    private readonly ILogger<StreamResumeEffect> _logger;
    private readonly IDisposable _startedRegistration;
    private readonly IDisposable _addedRegistration;
    private readonly IDisposable _updatedRegistration;
    private readonly IDisposable _settledRegistration;

    // Streams reported started on topics whose rows this client is not holding yet. The push
    // that reports them also triggers the refresh that upserts the row, so the resume waits
    // for that arrival instead of dying with the lookup.
    private readonly Dictionary<string, long?> _pending = [];

    public StreamResumeEffect(
        Dispatcher dispatcher,
        TopicsStore topicsStore,
        TopicStreams topicStreams,
        IStreamResumeService streamResumeService,
        ConversationReads reads,
        ILogger<StreamResumeEffect> logger)
    {
        _streamResumeService = streamResumeService;
        _logger = logger;

        _startedRegistration = dispatcher.RegisterHandler<RemoteStreamStarted>(action =>
        {
            if (topicsStore.State.Find(action.TopicId) is { } topic)
            {
                Follow(topic, action.Stream);
            }
            else if (!topicStreams.ToldOfAStart(action.TopicId, action.Stream))
            {
                _pending[action.TopicId] = action.Stream;
            }
        });

        // The row a pending stream was waiting for arrives as an upsert — the refresh's update
        // for a bumped row, or the add for one just created.
        _addedRegistration = dispatcher.RegisterHandler<AddTopic>(action => FollowIfPending(action.Topic));
        _updatedRegistration = dispatcher.RegisterHandler<UpdateTopic>(action => FollowIfPending(action.Topic));

        _settledRegistration = dispatcher.RegisterHandler<StopSettled>(action =>
            reads.StopSettledAsync(action.TopicId).LogFaults(_logger, nameof(StopSettled)));
    }

    private void FollowIfPending(StoredTopic topic)
    {
        if (_pending.Remove(topic.TopicId, out var stream))
        {
            Follow(topic, stream);
        }
    }

    // Detached on purpose: a followed stream is long-lived, so awaiting it would mean awaiting
    // the conversation.
    private void Follow(StoredTopic topic, long? stream) =>
        _streamResumeService.FollowAsync(topic, stream).LogFaults(_logger, nameof(RemoteStreamStarted));

    public void Dispose()
    {
        _startedRegistration.Dispose();
        _addedRegistration.Dispose();
        _updatedRegistration.Dispose();
        _settledRegistration.Dispose();
    }
}