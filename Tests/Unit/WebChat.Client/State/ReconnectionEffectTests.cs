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
            _spaceStore,
            _mockSessionService.Object,
            _mockStreamResumeService.Object,
            new TopicStreams(_dispatcher, _messagesStore),
            _dispatcher,
            _mockTopicService.Object,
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

    // The list caught up with was read before the delete committed: it said again what the server had
    // already confirmed gone.
    [Fact]
    public async Task ATopicDeletedWhileTheListIsCaughtUp_DoesNotComeBackWithIt()
    {
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        var listed = new TaskCompletionSource<HubResult<TopicPage>>();
        _mockTopicService
            .Setup(s => s.GetTopicPageAsync("agent-1", "default", null, false, TopicFilter.Everyone))
            .Returns(listed.Task);
        CreateEffect();
        _dispatcher.Dispatch(new ConnectionConnected());
        _dispatcher.Dispatch(new ConnectionReconnecting());
        _dispatcher.Dispatch(new ConnectionReconnected());

        _dispatcher.Dispatch(new TopicRemoved("topic-deleted"));
        listed.SetResult(HubResult<TopicPage>.Answered(new TopicPage(
            [TestChat.Topic("topic-deleted"), TestChat.Topic("topic-kept", chatId: 2, threadId: 2)], null, [])));

        await Eventually.Until(() => _topicsStore.State.Topics.Count > 0, "the list to be caught up");
        _topicsStore.State.Topics.Select(t => t.TopicId).ShouldBe(["topic-kept"]);
    }

    [Fact]
    // The sweep over every held topic is gone: the page says which replies are in flight, so
    // recovery resumes exactly those and asks about nothing else.
    public async Task WhenConnectionReconnected_ResumesOnlyTheStreamsThePageReported()
    {
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        var now = DateTimeOffset.UtcNow;
        _mockTopicService
            .Setup(s => s.GetTopicPageAsync("agent-1", "default", null, false, TopicFilter.Everyone))
            .ReturnsAsync(HubResult<TopicPage>.Answered(new TopicPage(
                [
                    new TopicMetadata("topic-1", 1, 1, "agent-1", "Topic 1", now, null),
                    new TopicMetadata("topic-2", 2, 2, "agent-1", "Topic 2", now, null)
                ],
                null,
                ["topic-2"])));

        _mockStreamResumeService
            .Setup(s => s.TryResumeStreamAsync(It.IsAny<StoredTopic>(), It.IsAny<bool>(), It.IsAny<bool>()))
            .Returns(Task.CompletedTask);

        CreateEffect();

        _dispatcher.Dispatch(new ConnectionConnected());
        _dispatcher.Dispatch(new ConnectionReconnecting());
        _dispatcher.Dispatch(new ConnectionReconnected());

        await TestChat.Eventually(() => _topicsStore.State.Topics.Count == 2);

        _mockStreamResumeService.Verify(
            s => s.TryResumeStreamAsync(It.Is<StoredTopic>(t => t.TopicId == "topic-2"), false, false),
            Times.Once);
        _mockStreamResumeService.Verify(
            s => s.TryResumeStreamAsync(It.Is<StoredTopic>(t => t.TopicId == "topic-1"), It.IsAny<bool>(), It.IsAny<bool>()),
            Times.Never);
    }

    // The person was reading the archive when the connection dropped. Catch-up re-reads that
    // range, not the ordinary one: the toggle stays visibly on, so ordinary rows underneath it
    // would be another list wearing the archive's clothes.
    [Fact]
    public async Task WhenConnectionReconnected_WhileShowingTheArchive_ReloadsTheArchivedRange()
    {
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new ShowArchivedTopics(true));
        var now = DateTimeOffset.UtcNow;
        _mockTopicService
            .Setup(s => s.GetTopicPageAsync("agent-1", "default", null, true, TopicFilter.Everyone))
            .ReturnsAsync(HubResult<TopicPage>.Answered(new TopicPage(
                [new TopicMetadata("topic-a", 1, 1, "agent-1", "Archived", now, null)], null)));

        CreateEffect();

        _dispatcher.Dispatch(new ConnectionConnected());
        _dispatcher.Dispatch(new ConnectionReconnecting());
        _dispatcher.Dispatch(new ConnectionReconnected());

        await TestChat.Eventually(() => _topicsStore.State.Topics.Count == 1);
        _topicsStore.State.Topics.Single().TopicId.ShouldBe("topic-a");
        _mockTopicService.Verify(
            s => s.GetTopicPageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), false, It.IsAny<TopicFilter?>()),
            Times.Never);
    }

    // The catch-up asks for the list that was showing when the connection came back, and the person may
    // have turned to another before it answers (the archive, a search, another person's): rows of the list
    // they left would sit under the one they are reading, as every other read of a page already refuses.
    [Fact]
    public async Task WhenThePersonTurnsToAnotherListBeforeTheCatchUpAnswers_ItsRowsAreNotShownUnderIt()
    {
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        var ordinary = new TaskCompletionSource<HubResult<TopicPage>>();
        _mockTopicService
            .Setup(s => s.GetTopicPageAsync("agent-1", "default", null, false, TopicFilter.Everyone))
            .Returns(ordinary.Task);
        CreateEffect();
        _dispatcher.Dispatch(new ConnectionConnected());
        _dispatcher.Dispatch(new ConnectionReconnecting());
        _dispatcher.Dispatch(new ConnectionReconnected());
        await TestChat.Eventually(() => _mockTopicService.Invocations.Any(i => i.Method.Name == nameof(ITopicService.GetTopicPageAsync)));

        _dispatcher.Dispatch(new ShowArchivedTopics(true));
        ordinary.SetResult(HubResult<TopicPage>.Answered(new TopicPage(
            [new TopicMetadata("topic-a", 1, 1, "agent-1", "Ordinary", DateTimeOffset.UtcNow, null)], null)));

        await Eventually.Settle();
        _topicsStore.State.Topics.ShouldBeEmpty();
        _topicsStore.State.ShowingArchived.ShouldBeTrue();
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
            .ReturnsAsync(HubResult<bool>.Answered(true));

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