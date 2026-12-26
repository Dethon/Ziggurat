using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Moq;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Contracts;
using WebChat.Client.Models;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Hub;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Space;
using WebChat.Client.State.Topics;

namespace Tests.Unit.WebChat.Client.State;

public sealed class ReconnectionEffectTests : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly ConnectionStore _connectionStore;
    private readonly TopicsStore _topicsStore;
    private readonly SpaceStore _spaceStore;
    private readonly MessagesStore _messagesStore;
    private readonly Mock<IChatSessionService> _mockSessionService;
    private readonly Mock<IStreamResumeService> _mockStreamResumeService;
    private readonly Mock<ITopicService> _mockTopicService;
    private readonly RecordingLogger<ReconnectionEffect> _logger = new();
    private ReconnectionEffect? _sut;

    public ReconnectionEffectTests()
    {
        _dispatcher = new Dispatcher();
        _connectionStore = new ConnectionStore(_dispatcher);
        _topicsStore = new TopicsStore(_dispatcher);
        _spaceStore = new SpaceStore(_dispatcher);
        _messagesStore = new MessagesStore(_dispatcher);
        _mockSessionService = new Mock<IChatSessionService>();
        _mockStreamResumeService = new Mock<IStreamResumeService>();
        _mockTopicService = new Mock<ITopicService>();

        _mockStreamResumeService
            .Setup(s => s.TryResumeStreamAsync(It.IsAny<StoredTopic>(), It.IsAny<bool>(), It.IsAny<bool>()))
            .Returns(Task.CompletedTask);
    }

    private void CreateEffect()
    {
        _sut = new ReconnectionEffect(
            _connectionStore,
            _topicsStore,
            _mockSessionService.Object,
            _mockStreamResumeService.Object,
            new TopicStreams(_dispatcher, _messagesStore),
            new TopicListReader(
                _dispatcher, _topicsStore, _spaceStore, _mockTopicService.Object, _mockStreamResumeService.Object,
                TimeProvider.System, new RecordingLogger<TopicListReader>()),
            _logger);
    }

    // The catch-up task is abandoned by construction, so a fault inside it — a server that
    // drops the topics call mid-recovery — must at least be logged rather than vanishing.
    [Fact]
    public async Task WhenTheCatchUpFaults_TheFaultIsLoggedRatherThanDiscarded()
    {
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _mockTopicService
            .Setup(s => s.GetTopicPageAsync("agent-1", "default", null, false, TopicFilter.Everyone))
            .ThrowsAsync(new InvalidOperationException("catch-up failed"));

        CreateEffect();

        _dispatcher.Dispatch(new ConnectionConnected());
        _dispatcher.Dispatch(new ConnectionReconnecting());
        _dispatcher.Dispatch(new ConnectionReconnected());

        var entry = await _logger.WaitForEntryAsync();
        entry.Exception.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("catch-up failed");
    }

    // What the page shows of the open conversation is as old as the interruption, and the history alone
    // lacks a reply still running: the resume reads both and draws them in one step, asked before the list.
    [Fact]
    public async Task WhenConnectionReconnected_TheOpenConversationIsReadAgainByItsResume_BeforeTheList()
    {
        var topic = new StoredTopic { TopicId = "topic-1", Name = "Open", AgentId = "agent-1", ChatId = 1, ThreadId = 1 };
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new TopicsLoaded([topic]));
        _dispatcher.Dispatch(new SelectTopic(topic.TopicId));
        var listed = new TaskCompletionSource<HubResult<TopicPage>>();
        _mockTopicService
            .Setup(s => s.GetTopicPageAsync("agent-1", "default", null, false, TopicFilter.Everyone))
            .Returns(listed.Task);

        CreateEffect();
        _dispatcher.Dispatch(new ConnectionConnected());
        _dispatcher.Dispatch(new ConnectionReconnecting());
        _dispatcher.Dispatch(new ConnectionReconnected());

        await Eventually.Until(() => _mockStreamResumeService.Invocations.Count > 0, "the conversation to be asked about");
        _mockStreamResumeService.Verify(
            s => s.TryResumeStreamAsync(It.Is<StoredTopic>(t => t.TopicId == "topic-1"), false, true), Times.Once);
        _mockTopicService.Verify(
            s => s.GetHistoryAsync(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<long>()), Times.Never);
    }

    // What changed while the page was not live is only learnt by reading the list again, from the top: paging
    // fetches backwards, so nothing else would show what moved above the cursor meanwhile.
    [Fact]
    public async Task WhenConnectionReconnected_TheListIsReadAgainFromTheTop()
    {
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new TopicsLoaded([new StoredTopic { TopicId = "topic-old", AgentId = "agent-1" }], "cursor-old"));
        _mockTopicService
            .Setup(s => s.GetTopicPageAsync("agent-1", "default", null, false, TopicFilter.Everyone))
            .ReturnsAsync(HubResult<TopicPage>.Answered(new TopicPage([TestChat.Topic("topic-1")], null)));

        CreateEffect();
        _dispatcher.Dispatch(new ConnectionConnected());
        _dispatcher.Dispatch(new ConnectionReconnecting());
        _dispatcher.Dispatch(new ConnectionReconnected());

        await Eventually.Until(
            () => _topicsStore.State.Topics.Select(t => t.TopicId).SequenceEqual(["topic-1"]), "the list to be caught up");
        _topicsStore.State.Paging.Cursor.ShouldBeNull();
    }

    // The open conversation had been scrolled deep into the list; catch-up replaces the list
    // with its first page, which does not hold that row. The session restart and the conversation read
    // again belong to the selection, not to the row's luck of being on page one.
    [Fact]
    public async Task WhenConnectionReconnected_ASelectedTopicBelowTheFirstPage_StillRestartsItsSession()
    {
        var deep = new StoredTopic
        { TopicId = "topic-deep", AgentId = "agent-1", ChatId = 123, ThreadId = 456, Name = "Deep" };
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new TopicsLoaded([deep]));
        _dispatcher.Dispatch(new SelectTopic("topic-deep"));

        var now = DateTimeOffset.UtcNow;
        _mockTopicService
            .Setup(s => s.GetTopicPageAsync("agent-1", "default", null, false, TopicFilter.Everyone))
            .ReturnsAsync(HubResult<TopicPage>.Answered(new TopicPage(
                [new TopicMetadata("topic-top", 9, 9, "agent-1", "Top", now, null)], null)));
        _mockSessionService
            .Setup(s => s.StartSessionAsync(It.IsAny<StoredTopic>()))
            .ReturnsAsync(SessionStart.Started);

        CreateEffect();

        _dispatcher.Dispatch(new ConnectionConnected());
        _dispatcher.Dispatch(new ConnectionReconnecting());
        _dispatcher.Dispatch(new ConnectionReconnected());

        await TestChat.Eventually(() => _mockSessionService.Invocations.Any(
            i => i.Method.Name == nameof(IChatSessionService.StartSessionAsync)));

        _mockSessionService.Verify(
            s => s.StartSessionAsync(It.Is<StoredTopic>(t => t.TopicId == "topic-deep")),
            Times.Once);
        _mockStreamResumeService.Verify(
            s => s.TryResumeStreamAsync(It.Is<StoredTopic>(t => t.TopicId == "topic-deep"), false, true), Times.Once);
    }

    public void Dispose()
    {
        _sut?.Dispose();
        _connectionStore.Dispose();
        _topicsStore.Dispose();
        _spaceStore.Dispose();
        _messagesStore.Dispose();
    }
}