using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Infrastructure.Conversations;
using McpChannelSignalR.McpTools;
using McpChannelSignalR.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;

namespace Tests.Unit.McpChannelSignalR;

public class CreateConversationToolTests
{
    private readonly SessionService _sessionService = new();
    private readonly StreamService _streamService;
    private readonly Mock<IHubNotificationSender> _hubSender = new();
    private readonly TopicTable _topics = new();
    private readonly IServiceProvider _services;

    public CreateConversationToolTests()
    {
        _streamService = new StreamService(
            _sessionService,
            new Mock<IThreadStateStore>().Object,
            new Mock<IPushNotificationService>().Object,
            TimeProvider.System,
            new Mock<ILogger<StreamService>>().Object);
        _services = new ServiceCollection()
            .AddSingleton(_sessionService)
            .AddSingleton(_streamService)
            .AddSingleton(_hubSender.Object)
            .AddSingleton(_topics.Store)
            .AddSingleton<IConversationFactory>(new ConversationFactory(_topics.Store, TimeProvider.System))
            .BuildServiceProvider();
    }

    private Task<string> AttachAsync(string conversationId, string prompt = "[download-complete] film.mkv")
    {
        return CreateConversationTool.McpRun(
            "jack", string.Empty, "fran", _services,
            initialPrompt: prompt, address: null, existingConversationId: conversationId);
    }

    [Fact]
    public async Task McpRun_AttachWithSession_CreatesStreamSeededWithPromptAndSender()
    {
        _sessionService.StartSession("topic-1", "jack", 7, 42, "default", "Downloads");

        var result = await AttachAsync("7:42");

        result.ShouldBe("7:42");
        _streamService.IsStreaming("topic-1").ShouldBeTrue();
        var state = _streamService.GetStreamState("topic-1");
        state.ShouldNotBeNull();
        state.CurrentPrompt.ShouldBe("[download-complete] film.mkv");
        state.CurrentSenderId.ShouldBe("fran");
        var userBubble = state.BufferedMessages.ShouldHaveSingleItem();
        userBubble.Content.ShouldBe("[download-complete] film.mkv");
        userBubble.UserMessage.ShouldNotBeNull();
        userBubble.UserMessage.SenderId.ShouldBe("fran");
    }

    // A fire's announce names the account it acts for, the one person offered Steer while it runs
    // (user's decision, 2026-12-09); a fire nobody vouched for names none.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task McpRun_AFiresAnnounceOpeningTheStream_IsItsPersonsToSteer(bool vouchedFor)
    {
        _sessionService.StartSession("topic-1", "jack", 7, 42, "default", "Downloads");

        await CreateConversationTool.McpRun(
            "jack", string.Empty, "login", _services, initialPrompt: "[Login handoff finished]",
            existingConversationId: "7:42",
            principal: vouchedFor ? new Principal("signalr", "fran", new Account("home", "fran")) : null);

        _streamService.QueueOf("topic-1").RunningFor.ShouldBe(vouchedFor ? "fran" : null);
    }

    // The stream's running turn is somebody's already: a fire announced into it takes nothing over.
    [Fact]
    public async Task McpRun_AFiresAnnounceIntoARunningStream_IsNobodysToSteer()
    {
        _sessionService.StartSession("topic-1", "jack", 7, 42, "default", "Downloads");
        _streamService.OpenOrHold("topic-1", "user prompt", "marta", new Account("home", "marta"), CancellationToken.None);

        await CreateConversationTool.McpRun(
            "jack", string.Empty, "login", _services, initialPrompt: "[Login handoff finished]",
            existingConversationId: "7:42", principal: new Principal("signalr", "fran", new Account("home", "fran")));

        _streamService.QueueOf("topic-1").RunningFor.ShouldBeNull();
    }

    // A review copy shows another channel's own turn, never a fire: neither its first turn, which mints
    // the topic, nor a later one is anybody's to steer from the copy.
    [Fact]
    public async Task McpRun_ATurnShownFromAnotherChannel_IsNobodysToSteer_FirstOrLater()
    {
        await ShowAsync("11:22", "a plate of paella");
        var topicId = _topics.Saved.ShouldHaveSingleItem().TopicId;
        _streamService.QueueOf(topicId).RunningFor.ShouldBeNull();
        await _streamService.WriteReplyAsync(new SendReplyParams
        {
            ConversationId = "11:22", Content = "about 80 g", ContentType = ReplyContentType.Text, IsComplete = true
        });
        _streamService.IsStreaming(topicId).ShouldBeFalse();

        await ShowAsync("11:22", "and the dessert");

        _streamService.IsStreaming(topicId).ShouldBeTrue();
        _streamService.QueueOf(topicId).RunningFor.ShouldBeNull();
    }

    [Fact]
    public async Task McpRun_AttachWithoutSession_ReturnsIdWithoutSideEffects()
    {
        var result = await AttachAsync("9:99");

        result.ShouldBe("9:99");
        _streamService.IsStreaming("9:99").ShouldBeFalse();
        _hubSender.Verify(s => s.SendToGroupAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task McpRun_AttachDuringActiveUserTurn_JoinsStreamWithoutStealingTeardown()
    {
        // A download alert can land while the user's own turn is streaming. The attach
        // joins the existing stream (one more pending turn); the stream survives the
        // first StreamComplete and tears down after the second.
        _sessionService.StartSession("topic-1", "jack", 7, 42, "default", "Downloads");
        _streamService.GetOrCreateStream("topic-1", "user prompt", "fran", CancellationToken.None);
        _streamService.TryIncrementPending("topic-1");

        await AttachAsync("7:42");
        await _streamService.WriteReplyAsync(new SendReplyParams
        {
            ConversationId = "7:42", Content = string.Empty,
            ContentType = ReplyContentType.StreamComplete, IsComplete = true
        });
        _streamService.IsStreaming("topic-1").ShouldBeTrue();

        await _streamService.WriteReplyAsync(new SendReplyParams
        {
            ConversationId = "7:42", Content = string.Empty,
            ContentType = ReplyContentType.StreamComplete, IsComplete = true
        });
        _streamService.IsStreaming("topic-1").ShouldBeFalse();
    }
    // A later target of a fan-out names the conversation the first target anchored, and a topic name:
    // the conversation is shown here, so a topic is minted over that very conversation — its history
    // key is the one the agent writes the turn under — the first time nothing holds it.
    [Fact]
    public async Task McpRun_AFanOutTargetOnAConversationNoTopicHolds_MintsATopicOverThatConversation()
    {
        var result = await ShowAsync("11:22", "a plate of paella");

        result.ShouldBe("11:22");
        var topic = _topics.Saved.ShouldHaveSingleItem();
        (topic.ChatId, topic.ThreadId, topic.AgentId, topic.Name).ShouldBe((11L, 22L, "sugary", "Meal estimate"));
        _sessionService.GetTopicIdByConversationId("11:22").ShouldBe(topic.TopicId);
        _streamService.GetStreamState(topic.TopicId).ShouldNotBeNull().CurrentPrompt.ShouldBe("a plate of paella");
        _hubSender.Verify(s => s.SendToGroupAsync(
            "space:home:default:user:fran", "OnTopicChanged",
            It.Is<TopicChangedNotification>(n => n.TopicId == topic.TopicId && n.ChangeType == TopicChangeType.Created),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // A topic an agent opens (a schedule's fire, a meal's copy) has its first turn streaming at once, and
    // the clients that were told of the topic are told of that stream too, as a later turn's are: a
    // client that only added the row held it at no messages, never showed its preview or its badge,
    // and treated it as read when opened.
    [Fact]
    public async Task McpRun_ATopicItMints_AnnouncesItsFirstStreamAfterTheTopic()
    {
        var sent = new List<string>();
        _hubSender.Setup(s => s.SendToGroupAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string method, object _, CancellationToken _) => sent.Add(method))
            .Returns(Task.CompletedTask);

        await ShowAsync("11:22", "a plate of paella");

        var topicId = _topics.Saved.ShouldHaveSingleItem().TopicId;
        sent.Distinct().ShouldBe(["OnTopicChanged", "OnStreamStarted"]);
        sent.LastIndexOf("OnTopicChanged").ShouldBeLessThan(sent.IndexOf("OnStreamStarted"));
        _hubSender.Verify(s => s.SendToGroupAsync(
            "space:home:default:user:fran", "OnStreamStarted",
            It.Is<StreamStartedNotification>(n => n.TopicId == topicId),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // The first turn of a topic an agent opens counts as the stream's running turn: a message queued
    // behind it (somebody answering a fired reminder while it streams) waits for that turn to end
    // rather than being sent the moment it is queued.
    [Fact]
    public async Task McpRun_AMessageQueuedBehindTheFirstTurnOfATopicItMints_WaitsForThatTurnToEnd()
    {
        await ShowAsync("11:22", "a plate of paella");
        var topicId = _topics.Saved.ShouldHaveSingleItem().TopicId;
        var sender = new SenderSnapshot(
            topicId, "session-1", new Principal("signalr", "fran", new Account("home", "fran")), "Fran",
            new ConversationIdentity(11, 22), "sugary", "default");

        var stream = _streamService.Hold(topicId).ShouldNotBeNull();
        _streamService.Enqueue(stream, sender, new TurnMessage("and dessert", null, null, null))
            .ShouldBe(Queueing.Queued);

        _streamService.Dispatches.TryRead(out _).ShouldBeFalse();
        await _streamService.WriteReplyAsync(new SendReplyParams
        {
            ConversationId = "11:22", Content = "about 80 g", ContentType = ReplyContentType.Text, IsComplete = true
        });
        _streamService.Dispatches.TryRead(out var next).ShouldBeTrue();
        next.Message.Message.Content.ShouldBe("and dessert");
        _streamService.IsStreaming(topicId).ShouldBeTrue();
    }

    // The prompt a minted topic opens with is buffered with the time it was sent, as a later turn's
    // is: a fired reminder's notice was drawn with no time while the page followed it live.
    [Fact]
    public async Task McpRun_ATopicItMints_BuffersItsPromptWithTheTimeItWasSent()
    {
        await ShowAsync("11:22", "a plate of paella");

        var topicId = _topics.Saved.ShouldHaveSingleItem().TopicId;
        var prompt = _streamService.GetStreamState(topicId).ShouldNotBeNull().BufferedMessages.ShouldHaveSingleItem();
        prompt.Content.ShouldBe("a plate of paella");
        prompt.UserMessage.ShouldNotBeNull().Timestamp.ShouldNotBeNull();
    }

    [Fact]
    public async Task McpRun_ALaterTurnOnTheSameConversation_AttachesToTheTopicItMinted()
    {
        await ShowAsync("11:22", "a plate of paella");
        var topicId = _topics.Saved.ShouldHaveSingleItem().TopicId;
        await _streamService.WriteReplyAsync(new SendReplyParams
        {
            ConversationId = "11:22", Content = string.Empty,
            ContentType = ReplyContentType.StreamComplete, IsComplete = true
        });
        _hubSender.Invocations.Clear();

        var result = await ShowAsync("11:22", "about 300 g");

        result.ShouldBe("11:22");
        _topics.Saved.ShouldHaveSingleItem();
        _streamService.GetStreamState(topicId).ShouldNotBeNull().BufferedMessages
            .ShouldContain(m => m.Content == "about 300 g" && m.UserMessage != null);
        _hubSender.Verify(s => s.SendToGroupAsync(
            "space:home:default:user:fran", "OnStreamStarted",
            It.Is<StreamStartedNotification>(n => n.TopicId == topicId),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // A schedule's or a download's turn in a topic somebody archived brings it back as a person's does.
    [Fact]
    public async Task McpRun_ATurnInATopicArchivedByHand_BringsItBackBeforeItsStreamIsTold()
    {
        await ShowAsync("11:22", "a plate of paella");
        _topics.Archive();
        _hubSender.Invocations.Clear();

        await ShowAsync("11:22", "about 300 g");

        _topics.Saved.ShouldHaveSingleItem().ArchivedByHand.ShouldBeFalse();
        _hubSender.Invocations
            .Where(i => i.Arguments[0] is "space:home:default:user:fran")
            .Select(i => i.Arguments[1])
            .Where(method => method is "OnTopicChanged" or "OnStreamStarted")
            .ShouldBe(["OnTopicChanged", "OnStreamStarted"]);
    }

    // A restart forgets the sessions and keeps the topics. The topic already holds the conversation,
    // so nothing is minted twice: the turn is delivered by persistence, as any turn with no live
    // session is (ADR 0035).
    [Fact]
    public async Task McpRun_AFanOutTargetOnAConversationATopicAlreadyHolds_MintsNoSecondTopic()
    {
        await ShowAsync("11:22", "a plate of paella");
        _sessionService.EndSession(_topics.Saved.Single().TopicId);

        var result = await ShowAsync("11:22", "about 300 g");

        result.ShouldBe("11:22");
        _topics.Saved.ShouldHaveSingleItem();
    }

    // Only a conversation spelled as WebChat spells one has a history a topic can read, so any other
    // id is attached to exactly as before and shown nowhere.
    [Fact]
    public async Task McpRun_AFanOutTargetOnAConversationNoTopicCanHold_MintsNothing()
    {
        var result = await ShowAsync("sched-morning-news-1", "a plate of paella");

        result.ShouldBe("sched-morning-news-1");
        _topics.Saved.ShouldBeEmpty();
    }

    // A private chat's conversation is the chat's, whichever agent answers it: on the shared Telegram
    // bot a chat switches agents with /agent, and one person writes to jack's and jonas's bots in one
    // chat. Each agent's turns are a history of their own, so each gets its copy, and the live session
    // follows the turn being announced: in pass 20 the jonas turns after a switch from sugary were
    // attached to sugary's topic and no copy of the jonas conversation was ever made.
    [Fact]
    public async Task McpRun_AnotherAgentsTurnOnAConversationAnAgentsCopyHolds_MintsThatAgentsOwnCopy()
    {
        await ShowAsync("11:22", "a plate of paella");
        var sugarys = _topics.Saved.ShouldHaveSingleItem();
        _hubSender.Invocations.Clear();

        var result = await ShowAsync("11:22", "what is seven times eight?", agentId: "jonas", topicName: "Telegram: Fran");

        result.ShouldBe("11:22");
        var jonas = _topics.Saved.Where(t => t.AgentId == "jonas").ShouldHaveSingleItem();
        (jonas.ChatId, jonas.ThreadId, jonas.Name).ShouldBe((11L, 22L, "Telegram: Fran"));
        _sessionService.GetTopicIdByConversationId("11:22").ShouldBe(jonas.TopicId);
        _streamService.GetStreamState(jonas.TopicId).ShouldNotBeNull().CurrentPrompt.ShouldBe("what is seven times eight?");
        (_streamService.GetStreamState(sugarys.TopicId)?.BufferedMessages ?? [])
            .ShouldNotContain(m => m.Content == "what is seven times eight?");
    }

    // Switching back finds the first agent's copy again rather than minting another, and its turn is
    // announced there.
    [Fact]
    public async Task McpRun_SwitchingBackToAnAgentWhoseCopyHoldsTheConversation_AttachesToThatCopy()
    {
        await ShowAsync("11:22", "a plate of paella");
        var sugarys = _topics.Saved.ShouldHaveSingleItem().TopicId;
        await ShowAsync("11:22", "what is seven times eight?", agentId: "jonas", topicName: "Telegram: Fran");
        await _streamService.WriteReplyAsync(new SendReplyParams
        {
            ConversationId = "11:22", Content = string.Empty,
            ContentType = ReplyContentType.StreamComplete, IsComplete = true
        });

        await ShowAsync("11:22", "about 300 g");

        _topics.Saved.Count.ShouldBe(2);
        _sessionService.GetTopicIdByConversationId("11:22").ShouldBe(sugarys);
        _streamService.GetStreamState(sugarys).ShouldNotBeNull().BufferedMessages
            .ShouldContain(m => m.Content == "about 300 g" && m.UserMessage != null);
    }

    // A topic whose session the conversation has moved on from ends without taking the newer one's
    // pointer with it.
    [Fact]
    public void EndSession_OfATopicTheConversationMovedOnFrom_LeavesTheNewerTopicHoldingIt()
    {
        _sessionService.StartSession("sugarys", "sugary", 11, 22, "default", "Telegram: Fran");
        _sessionService.StartSession("jonass", "jonas", 11, 22, "default", "Telegram: Fran");

        _sessionService.EndSession("sugarys");

        _sessionService.GetTopicIdByConversationId("11:22").ShouldBe("jonass");
        _sessionService.GetTopicIdByChatId(11).ShouldBe("jonass");
    }

    // Sugary's turns are the person's, so the copy is theirs: its news is for their own connections.
    private Task<string> ShowAsync(
        string conversationId, string prompt, string agentId = "sugary", string topicName = "Meal estimate") =>
        CreateConversationTool.McpRun(
            agentId, topicName, "sugary-app", _services,
            initialPrompt: prompt, address: null, existingConversationId: conversationId,
            principal: new Principal("sugary", "fran", new Account("home", "fran")));

    // What the factory and a turn's start ask of the thread store, kept in memory.
    private sealed class TopicTable
    {
        private readonly List<TopicMetadata> _saved = [];

        public TopicTable()
        {
            var store = new Mock<IThreadStateStore>();
            store.Setup(s => s.SaveTopicAsync(It.IsAny<TopicMetadata>(), It.IsAny<bool>()))
                .Callback((TopicMetadata topic, bool _) => _saved.Add(topic))
                .Returns(Task.CompletedTask);
            store.Setup(s => s.GetTopicByChatIdAndThreadIdAsync(
                    It.IsAny<string>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string agentId, long chatId, long threadId, CancellationToken _) =>
                    _saved.FirstOrDefault(t => t.AgentId == agentId && t.ChatId == chatId && t.ThreadId == threadId));
            store.Setup(s => s.SetTopicArchivedAsync(
                    "home", It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<bool>()))
                .ReturnsAsync((string _, string _, long _, string topicId, bool archived) =>
                {
                    var at = _saved.FindIndex(t => t.TopicId == topicId);
                    return _saved[at] = _saved[at] with { ArchivedByHand = archived };
                });
            Store = store.Object;
        }

        public void Archive() => _saved[0] = _saved[0] with { ArchivedByHand = true };

        public IThreadStateStore Store { get; }

        public IReadOnlyList<TopicMetadata> Saved => _saved;
    }
}