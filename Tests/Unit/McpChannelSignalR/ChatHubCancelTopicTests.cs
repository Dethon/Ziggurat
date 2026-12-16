using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Mcp.Hosting;
using McpChannelSignalR.Hubs;
using McpChannelSignalR.Services;
using McpChannelSignalR.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;
using Tests.Unit.McpChannelSignalR.Fixtures;

namespace Tests.Unit.McpChannelSignalR;

// Cancelling ends the turn, and the tool call a prompt was gating ends with it. Left pending, the
// request waits for an answer nobody owes it: the agent's turn is already gone, the modal stays up
// over a stream that no longer exists, and the topic keeps reporting a prompt to every page that
// resumes it. Deleting a topic has always cleared them; cancelling one has to as well. What ends the
// call is the agent's cancel wherever an agent was told; only with none to tell is it answered here.
public class ChatHubCancelTopicTests : IDisposable
{
    private const string TopicId = "topic-1";

    private readonly ChannelInbox _inbox = new(new FakeTimeProvider());
    private readonly SessionService _sessionService = new();
    private readonly StreamService _streamService;
    private readonly ApprovalService _approvalService;
    private readonly ChatHub _hub;

    public ChatHubCancelTopicTests()
    {
        _streamService = new StreamService(
            _sessionService,
            new Mock<IThreadStateStore>().Object,
            new Mock<IPushNotificationService>().Object,
            TimeProvider.System,
            NullLogger<StreamService>.Instance);

        _approvalService = new ApprovalService(
            _streamService,
            _sessionService,
            new Mock<IThreadStateStore>().Object,
            new Mock<IHubNotificationSender>().Object,
            new Mock<IPushNotificationService>().Object,
            new AccountConnections(),
            NullLogger<ApprovalService>.Instance);

        _hub = new ChatHub(
            _sessionService,
            _streamService,
            _approvalService,
            new ChannelNotificationEmitter(_inbox, DeliveryPolicy.Broadcast),
            new Mock<IAgentCatalog>().Object,
            new Mock<IThreadStateStore>().Object,
            pushSubscriptionStore: null!,
            attachmentService: HubParts.NoUploads(),
            new Mock<IHubNotificationSender>().Object,
            new RetentionSettings(),
            new DictationSettings(), new VoiceModeSettings(), HubParts.Speech(),
            HubParts.Turns(_streamService, new ChannelNotificationEmitter(new ChannelInbox(new FakeTimeProvider()), DeliveryPolicy.Broadcast), new VouchingAccounts()),
            HubParts.News(_streamService, new Mock<IThreadStateStore>().Object, new Mock<IHubNotificationSender>().Object),
            new HouseholdSpacesAccounts(),
            NullLogger<ChatHub>.Instance)
        {
            Context = new SignedInCaller()
        };

        _sessionService.StartSession(TopicId, "jack", 7, 42);
    }

    // The agent polling is the agent told: its cancel ends the turn, and the call with it.
    private async Task<ChannelInboxItem?> AgentPollsAsync() =>
        (await _inbox.ReceiveAsync("agent", TimeSpan.Zero, CancellationToken.None)).SingleOrDefault();

    [Fact]
    public async Task CancelTopic_WithItsAgentTold_TakesThePromptDown_AndAnswersNothingForAnybody()
    {
        await AgentPollsAsync();
        _streamService.GetOrCreateStream(TopicId, "prompt", "fran", CancellationToken.None);
        IReadOnlyList<ToolApprovalRequest> requests =
            [new ToolApprovalRequest("msg-1", "mcp__server__tool", new Dictionary<string, object?>())];
        var approvalTask = _approvalService.RequestApprovalAsync(
            new RequestApprovalParams { ConversationId = "7:42", Mode = ApprovalMode.Request, Requests = requests });

        await _hub.CancelTopic(TopicId);

        _approvalService.GetPendingApprovalForTopic(TopicId).ShouldBeNull();
        (await AgentPollsAsync()).ShouldNotBeNull().Kind.ShouldBe(ChannelInboxItemKind.Cancel);
        await Eventually.Settle();
        approvalTask.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task CancelTopic_WithItsAgentTold_TakesTheQuestionDown_AndAnswersNothingForAnybody()
    {
        await AgentPollsAsync();
        _streamService.GetOrCreateStream(TopicId, "prompt", "fran", CancellationToken.None);
        var asked = _approvalService.AskQuestionAsync(new AskQuestionParams
        {
            QuestionId = Guid.NewGuid().ToString("N"), ConversationId = "7:42", Question = "Which jam?"
        });

        await _hub.CancelTopic(TopicId);

        _approvalService.PendingQuestionsForTopic(TopicId).ShouldBeEmpty();
        await Eventually.Settle();
        asked.IsCompleted.ShouldBeFalse();
    }

    // Nobody polls: a cancel no agent takes ends no call, so the call is answered here.
    [Fact]
    public async Task CancelTopic_WithNoAgentToTell_EndsThePromptTheCancelledTurnWasWaitingOn()
    {
        _streamService.GetOrCreateStream(TopicId, "prompt", "fran", CancellationToken.None);

        IReadOnlyList<ToolApprovalRequest> requests =
            [new ToolApprovalRequest("msg-1", "mcp__server__tool", new Dictionary<string, object?>())];

        var approvalTask = _approvalService.RequestApprovalAsync(
            new RequestApprovalParams { ConversationId = "7:42", Mode = ApprovalMode.Request, Requests = requests });

        _approvalService.GetPendingApprovalForTopic(TopicId).ShouldNotBeNull();

        await _hub.CancelTopic(TopicId);

        (await approvalTask).ShouldBe("rejected");
        _approvalService.GetPendingApprovalForTopic(TopicId).ShouldBeNull();
    }

    // The model's own question holds its call open the same way, and is answered by nobody.
    [Fact]
    public async Task CancelTopic_WithNoAgentToTell_EndsTheQuestionTheCancelledTurnWasWaitingOn()
    {
        _streamService.GetOrCreateStream(TopicId, "prompt", "fran", CancellationToken.None);
        var asked = _approvalService.AskQuestionAsync(new AskQuestionParams
        {
            QuestionId = Guid.NewGuid().ToString("N"), ConversationId = "7:42", Question = "Which jam?"
        });
        _approvalService.PendingQuestionsForTopic(TopicId).ShouldHaveSingleItem();

        await _hub.CancelTopic(TopicId);

        (await asked).Answer.ShouldBeNull();
        _approvalService.PendingQuestionsForTopic(TopicId).ShouldBeEmpty();
    }

    public void Dispose() => _streamService.Dispose();
}