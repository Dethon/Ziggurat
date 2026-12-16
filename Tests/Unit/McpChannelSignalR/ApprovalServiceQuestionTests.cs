using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Services;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;

namespace Tests.Unit.McpChannelSignalR;

// The model's own question for the turn's person (ask_question), as this server keeps it: drawn from
// the topic's stream, answered in words, and waiting for a person who is not there yet.
public class ApprovalServiceQuestionTests : IDisposable
{
    private readonly SessionService _sessionService = new();
    private readonly StreamService _streamService;
    private readonly Mock<IHubNotificationSender> _hubSender = new();
    private readonly Mock<IPushNotificationService> _push = new();
    private readonly Mock<IThreadStateStore> _threads = new();
    private readonly ApprovalService _sut;

    public ApprovalServiceQuestionTests()
    {
        _streamService = new StreamService(
            _sessionService,
            new Mock<IThreadStateStore>().Object,
            new Mock<IPushNotificationService>().Object,
            TimeProvider.System,
            new Mock<ILogger<StreamService>>().Object);

        _sut = new ApprovalService(
            _streamService,
            _sessionService,
            _threads.Object,
            _hubSender.Object,
            _push.Object,
            new AccountConnections(),
            new Mock<ILogger<ApprovalService>>().Object);
    }

    public void Dispose() => _streamService.Dispose();

    private static readonly Account _fran = new("home", "fran");

    private static AskQuestionParams Question(string? id = null, string text = "Which jam?", params string[] choices) => new()
    {
        QuestionId = id ?? Guid.NewGuid().ToString("N"), ConversationId = "100:200", Question = text, Choices = choices
    };

    // A page from before questions reads a chunk it does not know as its current message growing by
    // nothing only when the chunk is under that message's id; under none, it closed the bubble.
    [Fact]
    public async Task AskQuestionAsync_InATopic_WritesTheCardOnItsStream_UnderTheIdOfTheMessageLastWritten()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        var (channel, _) = _streamService.GetOrCreateStream("topic1", "prompt", "fran", CancellationToken.None);
        await _streamService.WriteMessageAsync("topic1", new ChatStreamMessage { Content = "Let me ask.", MessageId = "m1" });
        var reader = channel.Subscribe();
        var asking = Question(text: "Which jam?", choices: ["Plum", "Fig"]);

        _ = _sut.AskQuestionAsync(asking, _fran);

        var chunk = await reader.ReadAsync();
        chunk.MessageId.ShouldBe("m1");
        chunk.Content.ShouldBeNull();
        var card = chunk.Question.ShouldNotBeNull();
        (card.QuestionId, card.Question, card.AskedBy).ShouldBe((asking.QuestionId, "Which jam?", "fran"));
        card.Choices.ShouldBe(["Plum", "Fig"]);
        _sut.AskerOfQuestion(asking.QuestionId).ShouldBe(_fran);
    }

    // No part of the reply: a page joining later is handed what is still pending, never a question
    // answered since, which the backlog would have kept.
    [Fact]
    public void AskQuestionAsync_LeavesNothingInTheStreamsBacklog()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        _streamService.GetOrCreateStream("topic1", "prompt", "fran", CancellationToken.None);

        _ = _sut.AskQuestionAsync(Question(), _fran);

        (_streamService.GetStreamState("topic1")?.BufferedMessages ?? []).ShouldBeEmpty();
        _sut.PendingQuestionsForTopic("topic1").ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AnswerQuestionAsync_IsTheCallsAnswer_AndTakesTheCardOffEveryPage()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        _streamService.GetOrCreateStream("topic1", "prompt", "fran", CancellationToken.None);
        var asking = Question();
        var asked = _sut.AskQuestionAsync(asking, _fran);

        (await _sut.AnswerQuestionAsync(asking.QuestionId, "Plum, the dark one")).ShouldBeTrue();

        (await asked).Answer.ShouldBe("Plum, the dark one");
        _sut.PendingQuestionsForTopic("topic1").ShouldBeEmpty();
        (await _sut.AnswerQuestionAsync(asking.QuestionId, "Fig")).ShouldBeFalse();
        _hubSender.Verify(sender => sender.SendAsync(
                "OnQuestionResolved",
                new QuestionResolvedNotification("topic1", asking.QuestionId, null),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // Concurrent tool invocation is on: two questions, and an approval beside them, wait at once and
    // each is answered by its own id.
    [Fact]
    public async Task TwoQuestionsAndAnApproval_WaitAtOnce_EachAnsweredByItsOwnId()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        _streamService.GetOrCreateStream("topic1", "prompt", "fran", CancellationToken.None);
        var first = Question(text: "Which jam?");
        var second = Question(text: "How many jars?");
        var jam = _sut.AskQuestionAsync(first, _fran);
        var jars = _sut.AskQuestionAsync(second, _fran);
        var approval = _sut.RequestApprovalAsync(
            new RequestApprovalParams
            {
                ConversationId = "100:200", Mode = ApprovalMode.Request,
                Requests = [new ToolApprovalRequest("msg-1", "mcp__shop__buy", new Dictionary<string, object?>())]
            },
            _fran);

        _sut.PendingQuestionsForTopic("topic1").Select(q => q.Question).ShouldBe(["Which jam?", "How many jars?"]);
        _sut.GetPendingApprovalForTopic("topic1").ShouldNotBeNull();

        await _sut.AnswerQuestionAsync(second.QuestionId, "Six");

        (await jars).Answer.ShouldBe("Six");
        jam.IsCompleted.ShouldBeFalse();
        approval.IsCompleted.ShouldBeFalse();
        _sut.PendingQuestionsForTopic("topic1").ShouldHaveSingleItem().QuestionId.ShouldBe(first.QuestionId);
    }

    // Unlike an approval, which nobody to show it to answers at once: the person walked away from a
    // long task, and the page the push brings them back on draws the question and answers it.
    [Fact]
    public async Task AskQuestionAsync_WithNoLiveSession_Waits_AndIsDrawnByThePageThatOpensItsConversation()
    {
        var asking = Question();

        var asked = _sut.AskQuestionAsync(asking, _fran);

        await Eventually.Settle();
        asked.IsCompleted.ShouldBeFalse();
        _sut.TopicOfQuestion(asking.QuestionId).ShouldBeNull();

        _sessionService.StartSession("topic1", "agent1", 100, 200);

        _sut.PendingQuestionsForTopic("topic1").ShouldHaveSingleItem().QuestionId.ShouldBe(asking.QuestionId);
        _sut.TopicOfQuestion(asking.QuestionId).ShouldBe("topic1");
        await _sut.AnswerQuestionAsync(asking.QuestionId, "Fig");
        (await asked).Answer.ShouldBe("Fig");
    }

    [Fact]
    public async Task AskQuestionAsync_ItsTurnCalledOff_TakesTheCardDown()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        _streamService.GetOrCreateStream("topic1", "prompt", "fran", CancellationToken.None);
        using var calledOff = new CancellationTokenSource();
        var asking = Question();
        var asked = _sut.AskQuestionAsync(asking, _fran, calledOff.Token);

        await calledOff.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(asked);
        _sut.IsQuestionPending(asking.QuestionId).ShouldBeFalse();
        _hubSender.Verify(sender => sender.SendAsync(
                "OnQuestionResolved",
                new QuestionResolvedNotification("topic1", asking.QuestionId, null),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // Delete, and a stop with no agent to tell, end the topic's questions with nobody's answer. A
    // deleted topic's session ends before its questions do, so they are found by the topic they were
    // last under.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelPendingForTopicAsync_AnswersItsQuestionsWithNobodysAnswer(bool sessionEndedFirst)
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        _streamService.GetOrCreateStream("topic1", "prompt", "fran", CancellationToken.None);
        var asking = Question();
        var asked = _sut.AskQuestionAsync(asking, _fran);
        if (sessionEndedFirst)
        {
            _sessionService.EndSession("topic1");
        }

        await _sut.CancelPendingForTopicAsync("topic1");

        (await asked).Answer.ShouldBeNull();
        _sut.IsQuestionPending(asking.QuestionId).ShouldBeFalse();
        _hubSender.Verify(sender => sender.SendAsync(
                "OnQuestionResolved",
                new QuestionResolvedNotification("topic1", asking.QuestionId, null),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // Stopped with its agent told, the question is only taken down: nobody's answer raced the cancel,
    // and a turn it reached first went on to say nobody answered, a finished reply with nothing to
    // carry on.
    [Fact]
    public async Task CallOffForTopicAsync_TakesItsQuestionsOffEveryPage_AndLeavesTheirCallsToTheTurnsCancel()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        _streamService.GetOrCreateStream("topic1", "prompt", "fran", CancellationToken.None);
        using var turn = new CancellationTokenSource();
        var asking = Question();
        var asked = _sut.AskQuestionAsync(asking, _fran, turn.Token);

        await _sut.CallOffForTopicAsync("topic1");

        _sut.IsQuestionPending(asking.QuestionId).ShouldBeFalse();
        (await _sut.AnswerQuestionAsync(asking.QuestionId, "Fig")).ShouldBeFalse();
        await Eventually.Settle();
        asked.IsCompleted.ShouldBeFalse();

        await turn.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => asked);
        _hubSender.Verify(sender => sender.SendAsync(
                "OnQuestionResolved",
                new QuestionResolvedNotification("topic1", asking.QuestionId, null),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task CancelPendingForTopicAsync_LeavesAnotherTopicsQuestionWaiting()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        _sessionService.StartSession("topic2", "agent1", 300, 400);
        var asked = _sut.AskQuestionAsync(Question(), _fran);

        await _sut.CancelPendingForTopicAsync("topic2");

        await Eventually.Settle();
        asked.IsCompleted.ShouldBeFalse();
    }

    // The card is on a page its asker may not be looking at, so their devices are told, and a tap
    // opens the conversation holding it.
    [Fact]
    public async Task AskQuestionAsync_PushesItsAskersDevicesWithTheConversation()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200, spaceSlug: "kitchen", topicName: "Preserves");
        _streamService.GetOrCreateStream("topic1", "prompt", "fran", CancellationToken.None);

        _ = _sut.AskQuestionAsync(Question(text: "Which jam?"), _fran);

        await Eventually.Until(() => _push.Invocations.Count > 0, "the push to go out");
        _push.Verify(push => push.SendToPersonAsync(
                _fran, "kitchen",
                new PushNotice("Question for you", "Which jam? (Preserves)", "/kitchen", new PushTopic("agent1", "topic1")),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // With no session there is no conversation to open: the tap opens the app.
    [Fact]
    public async Task AskQuestionAsync_WithNoLiveSession_StillPushesItsAsker()
    {
        _ = _sut.AskQuestionAsync(Question(text: "Which jam?"), _fran);

        await Eventually.Until(() => _push.Invocations.Count > 0, "the push to go out");
        _push.Verify(push => push.SendToPersonAsync(
                _fran, "default", new PushNotice("Question for you", "Which jam?", "/", null), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // This server started again under a running turn, or a fire nobody watches asks: no page has the
    // conversation open here, but the store holds its topic under the agent that asked. The tap opens it,
    // and whoever may see the topic is told it waits, so its row is marked on a page that is elsewhere.
    [Fact]
    public async Task AskQuestionAsync_WithNoLiveSession_FindsTheTopicTheStoreHolds_PushesIt_AndTellsItsViewers()
    {
        var held = new TopicMetadata("topic1", 100, 200, "agent1", "Preserves", DateTimeOffset.UtcNow, null, "kitchen")
        {
            TenantId = "home"
        };
        _threads.Setup(t => t.GetTopicByChatIdAndThreadIdAsync("agent1", 100, 200, It.IsAny<CancellationToken>())).ReturnsAsync(held);
        var asking = Question(text: "Which jam?");

        _ = _sut.AskQuestionAsync(asking, _fran, agentId: "agent1");

        await Eventually.Until(() => _push.Invocations.Count > 0, "the push to go out");
        _push.Verify(push => push.SendToPersonAsync(
                _fran, "kitchen",
                new PushNotice("Question for you", "Which jam? (Preserves)", "/kitchen", new PushTopic("agent1", "topic1")),
                It.IsAny<CancellationToken>()),
            Times.Once);
        _hubSender.Verify(h => h.SendToGroupAsync(
            "space:home:kitchen", "OnQuestionAsked",
            It.Is<QuestionWaitingNotification>(n => n.TopicId == "topic1" && n.Asked.QuestionId == asking.QuestionId && n.SpaceSlug == "kitchen"),
            It.IsAny<CancellationToken>()), Times.Once);
        _sut.WaitingQuestions().ShouldHaveSingleItem().TopicId.ShouldBe("topic1");

        await _sut.AnswerQuestionAsync(asking.QuestionId, "Fig");
        _hubSender.Verify(h => h.SendToGroupAsync(
            "space:home:kitchen", "OnQuestionResolved", It.IsAny<QuestionResolvedNotification>(), It.IsAny<CancellationToken>()), Times.Once);
        _sut.WaitingQuestions().ShouldBeEmpty();
    }

    // The same news where a page does have it open: every page that may see the topic, on it or not.
    [Fact]
    public async Task AskQuestionAsync_InATopic_TellsWhoeverMaySeeItThatItWaits()
    {
        _threads.Setup(t => t.GetTopicByChatIdAndThreadIdAsync("agent1", 100, 200, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TopicMetadata("topic1", 100, 200, "agent1", "Preserves", DateTimeOffset.UtcNow, null) { TenantId = "home" });
        _sessionService.StartSession("topic1", "agent1", 100, 200, spaceSlug: "default");

        _ = _sut.AskQuestionAsync(Question(), _fran);

        await Eventually.Until(
            () => _hubSender.Invocations.Any(i => i.Arguments[1] is "OnQuestionAsked" && i.Arguments[0] is "space:home:default"),
            "the topic's viewers to be told");
    }

    [Fact]
    public async Task AskQuestionAsync_ActingForNobody_PushesNobody()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200);

        _ = _sut.AskQuestionAsync(Question());

        await Eventually.Settle();
        _push.VerifyNoOtherCalls();
    }
}