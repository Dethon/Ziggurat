using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Moq;
using Shouldly;
using Tests.Unit.WebChat.Client.Fixtures;
using WebChat.Client.Contracts;
using WebChat.Client.Models;
using WebChat.Client.State;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Space;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Topics;

namespace Tests.Unit.WebChat.Client.State;

public sealed class AgentSelectionEffectTests : IDisposable
{
    private static readonly AgentCatalogEntry _agentOne = new("agent-1", "Agent One", null);
    private static readonly AgentCatalogEntry _agentTwo = new("agent-2", "Agent Two", null);

    private readonly CallRecorder _calls = new();
    private readonly Dispatcher _dispatcher = new();
    private readonly TopicsStore _topicsStore;
    private readonly MessagesStore _messagesStore;
    private readonly StreamingStore _streamingStore;
    private readonly SpaceStore _spaceStore;
    private readonly Mock<IChatSessionService> _sessionService = new();
    private readonly FakeLocalStorageService _localStorage;
    private readonly FakeTopicService _topicService;
    private readonly TopicListReader _list;
    private readonly RecordingLogger<AgentSelectionEffect> _logger = new();
    private readonly AgentSelectionEffect _effect;

    public AgentSelectionEffectTests()
    {
        _topicsStore = new TopicsStore(_dispatcher);
        _messagesStore = new MessagesStore(_dispatcher);
        _streamingStore = new StreamingStore(_dispatcher);
        _spaceStore = new SpaceStore(_dispatcher);
        _localStorage = new FakeLocalStorageService(_calls);
        _topicService = new FakeTopicService(_calls);

        _list = new TopicListReader(
            _dispatcher, _topicsStore, _spaceStore, _topicService, new FakeStreamResumeService(), TimeProvider.System,
            new RecordingLogger<TopicListReader>());
        _effect = new AgentSelectionEffect(
            _topicsStore,
            _dispatcher,
            _sessionService.Object,
            _localStorage,
            _spaceStore,
            _list,
            _logger);
    }

    // Another space's list is a clean ordinary one, whether or not its agent is the one already shown.
    [Fact]
    public async Task ASpaceOpenedOnTheSameAgent_WhileTheArchiveIsRead_OpensOnItsOrdinaryList()
    {
        _dispatcher.Dispatch(new SetAgents([_agentOne]));
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new ShowArchivedTopics(true));
        _topicService.SeedTopic(TestChat.Topic("topic-kitchen", agentId: "agent-1") with { SpaceSlug = "kitchen" });

        _dispatcher.Dispatch(new SpaceValidated("kitchen", "Kitchen", "#123456"));

        await Tests.Eventually.Until(() => _topicsStore.State.Topics.Count > 0, "the space's list to be loaded");
        _topicsStore.State.ShowingArchived.ShouldBeFalse();
        _topicsStore.State.Topics.Select(t => t.TopicId).ShouldBe(["topic-kitchen"]);
    }

    [Fact]
    public void SelectAgent_FirstSelection_LoadsNothing()
    {
        _topicService.SeedTopic(TestChat.Topic("topic-1"));

        _dispatcher.Dispatch(new SelectAgent("agent-1"));

        _calls.Calls.ShouldBeEmpty();
        _sessionService.Verify(s => s.ClearSessions(), Times.Never);
    }

    [Fact]
    public async Task SelectAgent_SecondSelection_ClearsSessionPersistsAndReloadsTopics()
    {
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _topicService.SeedTopic(TestChat.Topic("topic-2", chatId: 11, threadId: 21, agentId: "agent-2"));
        _topicService.SetHistory(11, 21, TestChat.HistoryMessage("m-1", "hello"));

        _dispatcher.Dispatch(new SelectAgent("agent-2"));

        await Tests.Eventually.Until(() => _topicsStore.State.Topics.Count > 0, "the agent's list to be loaded");
        _sessionService.Verify(s => s.ClearSessions(), Times.Once);
        _localStorage.Values["selectedAgentId"].ShouldBe("agent-2");
        _topicsStore.State.Topics.Single().TopicId.ShouldBe("topic-2");

        // Switching agent costs one page of rows and nothing per conversation.
        _messagesStore.State.MessagesByTopic.ShouldBeEmpty();
        _calls.Calls.ShouldNotContain(call => call.StartsWith("history:"));
    }

    // A pick is the space's: the kitchen remembers its own, and the front page keeps its.
    [Fact]
    public async Task HandleAgentChangedAsync_InAnotherSpace_RemembersThePickForThatSpace()
    {
        _dispatcher.Dispatch(new SpaceValidated("kitchen", "Kitchen", "#123456"));
        _dispatcher.Dispatch(new SelectAgent("agent-1"));

        await _effect.HandleAgentChangedAsync("agent-2");

        _localStorage.Values["selectedAgentId:kitchen"].ShouldBe("agent-2");
        _localStorage.Values.ShouldNotContainKey("selectedAgentId");
    }

    // Moving to a space mid-session opens it on its own agent, which is the space's choice and not
    // the person's, so it is not remembered as their pick.
    [Fact]
    public async Task ASpaceOpenedMidSession_OpensOnItsDefaultAgentWithoutRememberingIt()
    {
        _dispatcher.Dispatch(new SetAgents([_agentOne, _agentTwo]));
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _topicService.SeedTopic(TestChat.Topic("topic-2", chatId: 11, threadId: 21, agentId: "agent-2") with { SpaceSlug = "kitchen" });

        _dispatcher.Dispatch(new SpaceValidated("kitchen", "Kitchen", "#123456", DefaultAgent: "agent-2"));

        await TestChat.Eventually(() => _topicsStore.State.SelectedAgentId == "agent-2");
        await TestChat.Eventually(() => _topicsStore.State.Topics.Count == 1);
        _localStorage.Values.ShouldNotContainKey("selectedAgentId:kitchen");
    }

    [Fact]
    public async Task HandleAgentChangedAsync_SameAgentAgain_DoesNothing()
    {
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _calls.Reset();

        await _effect.HandleAgentChangedAsync("agent-1");

        _calls.Calls.ShouldBeEmpty();
        _sessionService.Verify(s => s.ClearSessions(), Times.Never);
    }

    [Fact]
    public async Task SetAgents_DropsTheSelectedAgent_EmptiesTheTopicList()
    {
        _dispatcher.Dispatch(new SetAgents([_agentOne, _agentTwo]));
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _dispatcher.Dispatch(new TopicsLoaded([StoredTopicFor("topic-1")]));

        _dispatcher.Dispatch(new SetAgents([]));

        await TestChat.Eventually(() => _topicsStore.State.Topics.Count == 0);
        _topicsStore.State.SelectedAgentId.ShouldBeNull();
        _localStorage.Values["selectedAgentId"].ShouldBe("");
    }

    [Fact]
    public async Task Dispatch_SelectAgent_FaultIsLoggedRatherThanDiscarded()
    {
        _dispatcher.Dispatch(new SelectAgent("agent-1"));
        _topicService.ThrowOnGetAllTopics = new InvalidOperationException("topic list unavailable");

        _dispatcher.Dispatch(new SelectAgent("agent-2"));

        var entry = await _logger.WaitForEntryAsync();
        entry.Exception.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("topic list unavailable");
    }

    private static StoredTopic StoredTopicFor(string topicId) =>
        StoredTopic.FromMetadata(TestChat.Topic(topicId));

    public void Dispose()
    {
        _effect.Dispose();
        _list.Dispose();
        _topicsStore.Dispose();
        _messagesStore.Dispose();
        _streamingStore.Dispose();
        _spaceStore.Dispose();
    }
}