using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using McpChannelSignalR.Services;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;

namespace Tests.Unit.McpChannelSignalR;

public class ApprovalServiceTests : IDisposable
{
    private readonly SessionService _sessionService = new();
    private readonly StreamService _streamService;
    private readonly Mock<IHubNotificationSender> _hubSender = new();
    private readonly Mock<IPushNotificationService> _push = new();
    private readonly Mock<IThreadStateStore> _threads = new();
    private readonly AccountConnections _connections = new();
    private readonly ApprovalService _sut;

    public ApprovalServiceTests()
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
            _connections,
            new Mock<ILogger<ApprovalService>>().Object);
    }

    private static readonly Account _fran = new("home", "fran");

    private static IReadOnlyList<ToolApprovalRequest> Buy() =>
        [new ToolApprovalRequest("msg-1", "mcp__shop__buy", new Dictionary<string, object?>())];

    private static OfferApprovalParams Offer(string approvalId) => new()
    {
        ApprovalId = approvalId, ConversationId = "31:41", Asker = _fran, AgentId = "jonas", Requests = Buy()
    };

    // The question's own id is the one it is answered and settled by, so the relay can name it here.
    [Fact]
    public void RequestApprovalAsync_KeepsTheQuestionUnderItsOwnId_AndNamesItsAsker()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        _streamService.GetOrCreateStream("topic1", "prompt", "user1");
        var approvalId = Guid.NewGuid().ToString("N");

        _ = _sut.RequestApprovalAsync(
            new RequestApprovalParams
            {
                ConversationId = "100:200", Requests = Buy(), ApprovalId = approvalId
            },
            _fran);

        var pending = _sut.PendingApprovalsForTopic("topic1").ShouldHaveSingleItem();
        pending.ApprovalId.ShouldBe(approvalId);
        pending.AskedBy.ShouldBe("fran");
        _sut.AskerOf(approvalId).ShouldBe(_fran);
    }

    // Concurrent tool invocation asks two at once, and a page opening the conversation is told of both,
    // oldest first: told of one, it hid the other until the turn ended waiting for it.
    [Fact]
    public void PendingApprovalsForTopic_TwoAskedAtOnce_AreBothTold_OldestFirst()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        _streamService.GetOrCreateStream("topic1", "prompt", "user1");
        var ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid().ToString("N")).ToList();

        ids.ForEach(id => _ = _sut.RequestApprovalAsync(
            new RequestApprovalParams { ConversationId = "100:200", Requests = Buy(), ApprovalId = id }, _fran));

        _sut.PendingApprovalsForTopic("topic1").Select(p => p.ApprovalId).ShouldBe(ids);
        _sut.PendingApprovalsForTopic("topic2").ShouldBeEmpty();
    }

    // The stream carries the card where there is one. Where there is none (this server started again under the turn)
    // the topic's viewers are told of it themselves, and nobody else is, whether or not the session says which space
    // it is in.
    [Theory]
    [InlineData(true, "kitchen", null)]
    [InlineData(false, "kitchen", "space:home:kitchen")]
    [InlineData(false, null, "space:home:default")]
    public async Task RequestApprovalAsync_WithNoStreamToWriteItOn_TellsTheTopicsViewers(
        bool streams, string? spaceSlug, string? told)
    {
        _threads.Setup(t => t.GetTopicByChatIdAndThreadIdAsync("agent1", 100, 200, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TopicMetadata("topic1", 100, 200, "agent1", "Groceries", DateTimeOffset.UtcNow, null) { TenantId = "home" });
        _sessionService.StartSession("topic1", "agent1", 100, 200, spaceSlug: spaceSlug);
        if (streams)
        {
            _streamService.GetOrCreateStream("topic1", "prompt", "fran");
        }

        var approvalId = Guid.NewGuid().ToString("N");
        _ = _sut.RequestApprovalAsync(
            new RequestApprovalParams { ConversationId = "100:200", Requests = Buy(), ApprovalId = approvalId }, _fran);

        await Eventually.Until(() => _push.Invocations.Count > 0, "the approval to be asked");
        var pushed = _hubSender.Invocations.Select(i => (Group: i.Arguments[0], Method: i.Arguments[1], Said: i.Arguments[2]));
        if (told is null)
        {
            pushed.ShouldBeEmpty();
            return;
        }

        var (group, method, said) = pushed.ShouldHaveSingleItem();
        (group, method).ShouldBe((told, "OnApprovalAsked"));
        var asked = said.ShouldBeOfType<ApprovalAskedNotification>();
        (asked.TopicId, asked.Request.ApprovalId, asked.Request.AskedBy).ShouldBe(("topic1", approvalId, "fran"));
    }

    // A question asked in a topic is its asker's phone's news too: the card renders on a page they
    // may not be looking at, so their devices are told, and a tap opens the conversation it is in.
    // The worker stays quiet on a page showing the space, as it does for a finished reply.
    [Fact]
    public async Task RequestApprovalAsync_InATopic_PushesItsAskersDevicesWithTheConversation()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200, spaceSlug: "kitchen", topicName: "Groceries");
        _streamService.GetOrCreateStream("topic1", "prompt", "fran");

        _ = _sut.RequestApprovalAsync(
            new RequestApprovalParams
            {
                ConversationId = "100:200", Requests = Buy(),
                ApprovalId = Guid.NewGuid().ToString("N")
            },
            _fran);

        await Eventually.Until(() => _push.Invocations.Count > 0, "the push to go out");
        _push.Verify(push => push.SendToPersonAsync(
                _fran, "kitchen",
                new PushNotice("Approval needed", "Approve buy? (Groceries)", "/kitchen", new PushTopic("agent1", "topic1")),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // A turn acting for nobody has nobody whose phone to tell.
    [Fact]
    public async Task RequestApprovalAsync_InATopicForNobody_PushesNothing()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200, spaceSlug: "kitchen");
        _streamService.GetOrCreateStream("topic1", "prompt", "user1");

        _ = _sut.RequestApprovalAsync(
            new RequestApprovalParams
            {
                ConversationId = "100:200", Requests = Buy(),
                ApprovalId = Guid.NewGuid().ToString("N")
            });

        await Eventually.Settle();
        _push.VerifyNoOtherCalls();
    }

    // Answered on another channel, the question still lets through what it asked about here, and every
    // browser showing the card is told it was answered elsewhere.
    [Fact]
    public async Task SettleApprovalAsync_ApprovedElsewhere_LetsTheCallThroughAndSaysAnsweredElsewhere()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        var channel = _streamService.GetOrCreateStream("topic1", "prompt", "user1");
        var reader = channel.Subscribe();
        var approvalId = Guid.NewGuid().ToString("N");
        var asked = _sut.RequestApprovalAsync(
            new RequestApprovalParams
            {
                ConversationId = "100:200", Requests = Buy(), ApprovalId = approvalId
            },
            _fran);

        await _sut.SettleApprovalAsync(approvalId, ToolApprovalResult.Approved);

        (await asked).ShouldBe("approved");
        (await reader.ReadAsync()).ApprovalRequest.ShouldNotBeNull();
        _hubSender.Verify(sender => sender.SendAsync(
                "OnApprovalResolved",
                new ApprovalResolvedNotification("topic1", approvalId, null, true),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // Let through by its asker's own waiver, nobody answered it anywhere: the card goes, saying nothing.
    [Fact]
    public async Task SettleApprovalAsync_LetThroughByAWaiver_TakesTheCardDown()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        var approvalId = Guid.NewGuid().ToString("N");
        _ = _sut.RequestApprovalAsync(
            new RequestApprovalParams { ConversationId = "100:200", Requests = Buy(), ApprovalId = approvalId }, _fran);

        await _sut.SettleApprovalAsync(approvalId, ToolApprovalResult.AutoApproved);

        _hubSender.Verify(sender => sender.SendAsync(
                "OnApprovalResolved", new ApprovalResolvedNotification("topic1", approvalId), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // The yes that waives, from this card or another channel's: every page of its asker shows the conversation's
    // switch on. An offer about a conversation this server holds no topic of has no switch to show.
    [Theory]
    [InlineData(false, false, "topic1")]
    [InlineData(false, true, "topic1")]
    [InlineData(true, false, "topic1")]
    [InlineData(true, false, null)]
    public async Task AWaivingAnswer_IsToldToItsAskersPages(bool offered, bool elsewhere, string? topicId)
    {
        _connections.Opened("fran");
        if (topicId is not null)
        {
            _sessionService.StartSession(topicId, "agent1", 100, 200);
        }

        var approvalId = Guid.NewGuid().ToString("N");
        var asked = offered
            ? _sut.OfferApprovalAsync(Offer(approvalId) with { ConversationId = "100:200" })
            : _sut.RequestApprovalAsync(
                new RequestApprovalParams { ConversationId = "100:200", Requests = Buy(), ApprovalId = approvalId }, _fran);

        await (elsewhere
            ? _sut.SettleApprovalAsync(approvalId, ToolApprovalResult.ApprovedForConversation)
            : _sut.RespondToApprovalAsync(approvalId, nameof(ToolApprovalResult.ApprovedForConversation)));

        ChannelProtocol.ParseApprovalAnswer(await asked).ShouldBe(ToolApprovalResult.ApprovedForConversation);
        _hubSender.Invocations.Where(i => "OnApprovalsWaived".Equals(i.Arguments[1])).Select(i => (i.Arguments[0], i.Arguments[2]))
            .ShouldBe(topicId is null ? [] : [("account:fran", (object)new ApprovalsWaivedNotification(topicId, true))]);
    }

    // Called off — answered elsewhere before the settle could name it, or the turn stopped — the
    // card is taken down like an answered one, and nothing is left pending.
    [Fact]
    public async Task RequestApprovalAsync_CalledOff_TakesTheCardDown()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        _streamService.GetOrCreateStream("topic1", "prompt", "user1");
        using var calledOff = new CancellationTokenSource();
        var approvalId = Guid.NewGuid().ToString("N");
        var asked = _sut.RequestApprovalAsync(
            new RequestApprovalParams
            {
                ConversationId = "100:200", Requests = Buy(), ApprovalId = approvalId
            },
            _fran, calledOff.Token);

        await calledOff.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(asked);
        _sut.IsApprovalPending(approvalId).ShouldBeFalse();
        _hubSender.Verify(sender => sender.SendAsync(
                "OnApprovalResolved",
                new ApprovalResolvedNotification("topic1", approvalId),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // Offered to an account, the question goes to that person's connections wherever they are, and
    // is theirs to answer from any of them.
    [Fact]
    public async Task OfferApprovalAsync_GoesToTheAskersConnections_AndTheirAnswerIsTheOffersAnswer()
    {
        _connections.Opened("fran");
        var approvalId = Guid.NewGuid().ToString("N");

        var offered = _sut.OfferApprovalAsync(Offer(approvalId));

        _hubSender.Verify(sender => sender.SendToGroupAsync(
                "account:fran", "OnApprovalOffered",
                It.Is<ApprovalOfferedNotification>(n => n.Request.ApprovalId == approvalId && n.Request.AskedBy == "fran"),
                It.IsAny<CancellationToken>()),
            Times.Once);
        _sut.OfferedTo("fran").ShouldHaveSingleItem().ApprovalId.ShouldBe(approvalId);
        _sut.OfferedTo("laura").ShouldBeEmpty();
        _push.VerifyNoOtherCalls();

        await _sut.RespondToApprovalAsync(approvalId, "approvedandremember");

        (await offered).ShouldBe("approvedandremember");
    }

    // With no chat client open anywhere, the person's devices are told instead, and the question
    // waits for them to open it.
    [Fact]
    public void OfferApprovalAsync_ToSomeoneWithNoConnectionOpen_IsPushedToTheirDevices()
    {
        var approvalId = Guid.NewGuid().ToString("N");

        _ = _sut.OfferApprovalAsync(Offer(approvalId));

        _push.Verify(push => push.SendToPersonAsync(
                It.Is<Account>(a => a.UserId == "fran"), SpaceConfig.DefaultSlug, It.Is<PushNotice>(n => n.Body.Contains("buy")),
                It.IsAny<CancellationToken>()),
            Times.Once);
        _sut.OfferedTo("fran").ShouldHaveSingleItem().ApprovalId.ShouldBe(approvalId);
    }

    [Fact]
    public async Task SettleApprovalAsync_AnOfferAnsweredElsewhere_IsNoAnswerHere_AndSaysSoToItsAsker()
    {
        _connections.Opened("fran");
        var approvalId = Guid.NewGuid().ToString("N");
        var offered = _sut.OfferApprovalAsync(Offer(approvalId));

        await _sut.SettleApprovalAsync(approvalId, ToolApprovalResult.Rejected);

        (await offered).ShouldBe(ChannelProtocol.NoAnswer);
        _sut.OfferedTo("fran").ShouldBeEmpty();
        _hubSender.Verify(sender => sender.SendToGroupAsync(
                "account:fran", "OnApprovalResolved",
                new ApprovalResolvedNotification("", approvalId, null, true),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // The id is all a browser sends to answer an approval, so it must not be guessable: a full
    // 128-bit GUID, not the eight hex characters a caller could walk through.
    [Fact]
    public void RequestApprovalAsync_MintsAFullGuidAsTheApprovalId()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        _streamService.GetOrCreateStream("topic1", "prompt", "user1");

        IReadOnlyList<ToolApprovalRequest> requests =
            [new ToolApprovalRequest("msg-1", "mcp__server__tool", new Dictionary<string, object?>())];

        _ = _sut.RequestApprovalAsync(
            new RequestApprovalParams { ConversationId = "100:200", Requests = requests });

        var pending = _sut.PendingApprovalsForTopic("topic1").ShouldHaveSingleItem();
        pending.ApprovalId.Length.ShouldBe(32);
        Guid.TryParseExact(pending.ApprovalId, "N", out _).ShouldBeTrue();
    }

    // The call the card asked about streamed with the reply as the model wrote it, and its answer (or the
    // refusal a turned-down call ends the turn on) follows as its result: the card's answer writes nothing
    // more into the topic, approved or not.
    [Fact]
    public async Task RequestApprovalAsync_Answered_WritesNothingBesideTheCard()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        var channel = _streamService.GetOrCreateStream("topic1", "prompt", "user1");
        var reader = channel.Subscribe();

        IReadOnlyList<ToolApprovalRequest> requests =
            [new ToolApprovalRequest("msg-1", "mcp__library__file_search", new Dictionary<string, object?>())];

        var approvalTask = _sut.RequestApprovalAsync(
            new RequestApprovalParams { ConversationId = "100:200", Requests = requests });

        var pending = _sut.PendingApprovalsForTopic("topic1").ShouldHaveSingleItem();
        await _sut.RespondToApprovalAsync(pending.ApprovalId, "approved");
        (await approvalTask).ShouldBe("approved");

        (await reader.ReadAsync()).ApprovalRequest.ShouldNotBeNull();
        await Eventually.Settle();
        reader.TryRead(out _).ShouldBeFalse();
    }

    // ADR-0035: a question nobody can see must not hold the turn. A request-mode approval with
    // no live session used to register under a value matching nothing and await an answer no
    // deletion could release; it is answered at once as not answered here, which ends it unless
    // its asker is offered it somewhere else.
    [Fact]
    public async Task RequestApprovalAsync_NoLiveSession_IsNoAnswerAtOnce()
    {
        IReadOnlyList<ToolApprovalRequest> requests =
            [new ToolApprovalRequest("msg-1", "tool", new Dictionary<string, object?>())];

        var approvalTask = _sut.RequestApprovalAsync(
            new RequestApprovalParams { ConversationId = "100:200", Requests = requests });

        // Bounded by the test, not the code: today this never completes.
        var completed = await Task.WhenAny(approvalTask, Task.Delay(TimeSpan.FromSeconds(5)));

        completed.ShouldBeSameAs(approvalTask);
        (await approvalTask).ShouldBe(ChannelProtocol.NoAnswer);
        // Nothing to leak and nothing for the cancellation sweep to miss — under the old
        // coercion the request registered itself under the conversation spelling.
        _sut.PendingApprovalsForTopic("100:200").ShouldBeEmpty();
    }

    // Stopped with its agent told, the prompt is only taken down: the agent's cancel ends the call, so
    // the turn is kept as stopped. Answered here as turned down, the answer raced that cancel, and a
    // turn it reached first ended on a call the person never turned down, with nothing to carry on.
    [Fact]
    public async Task CallOffForTopicAsync_TakesThePromptOffEveryBrowser_AndLeavesItsCallToItsTurnsCancel()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        _streamService.GetOrCreateStream("topic1", "prompt", "user1");
        using var turn = new CancellationTokenSource();
        IReadOnlyList<ToolApprovalRequest> requests =
            [new ToolApprovalRequest("msg-1", "tool", new Dictionary<string, object?>())];
        var approvalTask = _sut.RequestApprovalAsync(
            new RequestApprovalParams { ConversationId = "100:200", Requests = requests },
            ct: turn.Token);
        var pending = _sut.PendingApprovalsForTopic("topic1").ShouldHaveSingleItem();

        await _sut.CallOffForTopicAsync("topic1");

        _sut.PendingApprovalsForTopic("topic1").ShouldBeEmpty();
        await _sut.RespondToApprovalAsync(pending.ApprovalId, "approved");
        await Eventually.Settle();
        approvalTask.IsCompleted.ShouldBeFalse();

        await turn.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => approvalTask);
        _hubSender.Verify(
            sender => sender.SendAsync(
                "OnApprovalResolved",
                new ApprovalResolvedNotification("topic1", pending.ApprovalId),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // A cancelled turn ends the prompt it raised, so the browsers showing it are told the same way
    // an answer tells them. Without the push the modal stays up over a stream that is already gone,
    // and the only way out of it is answering for a tool call nobody is waiting on any more.
    [Fact]
    public async Task CancelPendingForTopicAsync_TakesThePromptOffEveryBrowser()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        _streamService.GetOrCreateStream("topic1", "prompt", "user1");

        IReadOnlyList<ToolApprovalRequest> requests =
            [new ToolApprovalRequest("msg-1", "tool", new Dictionary<string, object?>())];

        var approvalTask = _sut.RequestApprovalAsync(
            new RequestApprovalParams { ConversationId = "100:200", Requests = requests });

        var pending = _sut.PendingApprovalsForTopic("topic1").ShouldHaveSingleItem();

        await _sut.CancelPendingForTopicAsync("topic1");
        (await approvalTask).ShouldBe("rejected");

        _hubSender.Verify(
            sender => sender.SendAsync(
                "OnApprovalResolved",
                new ApprovalResolvedNotification("topic1", pending.ApprovalId),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // The push exists to take the prompt off every browser showing it. The tool calls it used to
    // carry were the stream's copy a second time.
    [Fact]
    public async Task RespondToApprovalAsync_Approved_PushesOnlyTheDismissal()
    {
        _sessionService.StartSession("topic1", "agent1", 100, 200);
        _streamService.GetOrCreateStream("topic1", "prompt", "user1");

        IReadOnlyList<ToolApprovalRequest> requests =
            [new ToolApprovalRequest("msg-1", "mcp__server__search", new Dictionary<string, object?>())];

        var approvalTask = _sut.RequestApprovalAsync(
            new RequestApprovalParams { ConversationId = "100:200", Requests = requests });

        var pending = _sut.PendingApprovalsForTopic("topic1").ShouldHaveSingleItem();
        await _sut.RespondToApprovalAsync(pending.ApprovalId, "approved");
        await approvalTask;

        _hubSender.Verify(
            sender => sender.SendAsync(
                "OnApprovalResolved",
                new ApprovalResolvedNotification("topic1", pending.ApprovalId),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    public void Dispose() => _streamService.Dispose();
}