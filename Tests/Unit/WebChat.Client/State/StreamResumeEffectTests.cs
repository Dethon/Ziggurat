using Domain.DTOs.WebChat;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Topics;

namespace Tests.Unit.WebChat.Client.State;

public sealed class StreamResumeEffectTests : IDisposable
{
    private readonly Dispatcher _dispatcher = new();
    private readonly TopicsStore _topicsStore;
    private readonly MessagesStore _messagesStore;
    private readonly StreamingStore _streamingStore;
    private readonly TopicStreams _topicStreams;
    private readonly TaskCompletionSource _running = new();
    private readonly FakeStreamResumeService _streamResumeService = new();
    private readonly FakeTopicService _topicService = new();
    private readonly RecordingLogger<StreamResumeEffect> _logger = new();
    private readonly StreamResumeEffect _effect;

    public StreamResumeEffectTests()
    {
        _topicsStore = new TopicsStore(_dispatcher);
        _messagesStore = new MessagesStore(_dispatcher);
        _streamingStore = new StreamingStore(_dispatcher);
        _topicStreams = new TopicStreams(_dispatcher, _messagesStore);

        _effect = new StreamResumeEffect(
            _dispatcher, _topicsStore, _topicStreams, _streamResumeService,
            new ConversationReads(
                _dispatcher, _topicService, _topicsStore, _messagesStore, new FakePageVisibility(),
                NullLogger<ConversationReads>.Instance),
            _logger);
    }

    [Fact]
    public async Task RemoteStreamStarted_KnownTopic_ResumesTheStream()
    {
        _dispatcher.Dispatch(new AddTopic(Topic("topic-1")));

        _dispatcher.Dispatch(new RemoteStreamStarted("topic-1"));

        await TestChat.Eventually(() => _streamResumeService.ResumedTopicIds.Contains("topic-1"));
        _streamingStore.State.StreamingTopics.ShouldNotContain("topic-1");
    }

    [Fact]
    public async Task RemoteStreamStarted_ARowCreatedMomentsLater_ResumesOnItsArrival()
    {
        _dispatcher.Dispatch(new RemoteStreamStarted("topic-1"));

        _dispatcher.Dispatch(new AddTopic(Topic("topic-1")));

        await TestChat.Eventually(() => _streamResumeService.ResumedTopicIds.Contains("topic-1"));
    }

    // The stream ended as Stop was pressed, before the agent had kept what it cut, and no page asks for it again unasked.
    [Fact]
    public async Task StopSettled_NamesWhatThePageDrewOfTheReplyStopped()
    {
        _dispatcher.Dispatch(new AddTopic(Topic("topic-1")));
        _dispatcher.Dispatch(new MessagesLoaded("topic-1", []));
        _dispatcher.Dispatch(new ReplyWritten("topic-1",
            new ChatMessageModel { Role = "assistant", Content = "Once upon ", MessageId = "m1" }));
        var topic = _topicsStore.State.Find("topic-1")!;
        _topicService.SetHistory(topic.ChatId, topic.ThreadId,
            new ChatHistoryMessage("m1", "assistant", "Once upon ", null, null, EntryId: "e1", IsInterrupted: true));

        _dispatcher.Dispatch(new StopSettled("topic-1"));

        await TestChat.Eventually(() => _messagesStore.State.MessagesByTopic["topic-1"].Single() is { EntryId: "e1", IsInterrupted: true });
    }

    // The wait is settled by the first arrival; later copies of the row are ordinary upserts.
    [Fact]
    public async Task RemoteStreamStarted_TheRowArrivingTwice_ResumesOnce()
    {
        _dispatcher.Dispatch(new RemoteStreamStarted("topic-1"));
        _dispatcher.Dispatch(new UpdateTopic(Topic("topic-1")));
        await TestChat.Eventually(() => _streamResumeService.ResumedTopicIds.Contains("topic-1"));

        _dispatcher.Dispatch(new UpdateTopic(Topic("topic-1")));

        _streamResumeService.ResumedTopicIds.Count.ShouldBe(1);
    }

    // A topic held by a resume whose row has left the list is told all the same, and waits for no row.
    [Fact]
    public void RemoteStreamStarted_ATopicBeingResumedWithNoRow_IsLeftToThatResume()
    {
        _topicStreams.TryBeginResume("topic-1");

        _dispatcher.Dispatch(new RemoteStreamStarted("topic-1"));
        _dispatcher.Dispatch(new AddTopic(Topic("topic-1")));

        _streamResumeService.ResumedTopicIds.ShouldBeEmpty();
    }

    private static StoredTopic Topic(string topicId) => new()
    {
        TopicId = topicId,
        ChatId = 123,
        ThreadId = 456,
        AgentId = "agent-1",
        Name = "Test Topic"
    };

    public void Dispose()
    {
        _running.TrySetResult();
        _effect.Dispose();
        _topicsStore.Dispose();
        _messagesStore.Dispose();
        _streamingStore.Dispose();
    }
}