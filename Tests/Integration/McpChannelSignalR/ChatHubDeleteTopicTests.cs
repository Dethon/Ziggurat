using Domain.Agents;
using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Infrastructure.StateManagers;
using Mcp.Hosting;
using McpChannelSignalR.Attachments;
using McpChannelSignalR.Hubs;
using McpChannelSignalR.Services;
using McpChannelSignalR.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit.McpChannelSignalR;
using Tests.Unit.McpChannelSignalR.Fixtures;

namespace Tests.Integration.McpChannelSignalR;

// Deleting a topic reaches Redis for the history and the topic record, so the whole call is
// exercised here rather than around it. Removing a conversation removes what was in it: the sweep
// would reach these files eventually, but deleting a topic is the person saying they want them
// gone now.
public sealed class ChatHubDeleteTopicTests : IClassFixture<RedisFixture>, IDisposable
{
    private const string TopicId = "topic-delete-1";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"attachments-{Guid.NewGuid():N}");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 8, 9, 12, 0, 0, TimeSpan.Zero));
    private readonly ChannelInbox _inbox;
    private readonly SessionService _sessionService = new();
    private readonly StreamService _streamService;
    private readonly AttachmentStore _store;
    private readonly RedisThreadStateStore _threads;
    private readonly ApprovalService _approvals;
    private readonly ChatHub _hub;

    public ChatHubDeleteTopicTests(RedisFixture redis)
    {
        var settings = new AttachmentSettings { StoragePath = _root };
        _store = new AttachmentStore(settings, new RetentionSettings(), new FakeConversationLiveness(), _time, NullLogger<AttachmentStore>.Instance);
        var attachments = new AttachmentService(
            settings,
            new AttachmentTickets(settings, _time),
            _store,
            NullLogger<AttachmentService>.Instance);

        _streamService = new StreamService(
            _sessionService,
            new Mock<IThreadStateStore>().Object,
            new Mock<IPushNotificationService>().Object,
            TimeProvider.System,
            NullLogger<StreamService>.Instance);

        var approvals = _approvals = new ApprovalService(
            _streamService,
            _sessionService,
            new Mock<IThreadStateStore>().Object,
            new Mock<IHubNotificationSender>().Object,
            new Mock<IPushNotificationService>().Object,
            new AccountConnections(),
            NullLogger<ApprovalService>.Instance);

        _inbox = new ChannelInbox(_time);
        _threads = new RedisThreadStateStore(redis.Connection, new RetentionSettings(), _time);
        _hub = new ChatHub(
            _sessionService,
            _streamService,
            approvals,
            new ChannelNotificationEmitter(_inbox, DeliveryPolicy.Broadcast),
            new Mock<IAgentCatalog>().Object,
            _threads,
            new Mock<IPushSubscriptionStore>().Object,
            attachments,
            new Mock<IHubNotificationSender>().Object,
            new RetentionSettings(),
            new DictationSettings(), new VoiceModeSettings(), HubParts.Speech(),
            HubParts.Turns(_streamService, new ChannelNotificationEmitter(new ChannelInbox(_time), DeliveryPolicy.Broadcast), new VouchingAccounts()),
            HubParts.News(_streamService, _threads, new Mock<IHubNotificationSender>().Object), new RecentSends(TimeProvider.System), new TopicBeginnings(TimeProvider.System),
            new HouseholdSpacesAccounts(),
            NullLogger<ChatHub>.Instance)
        {
            Context = new SignedInCaller()
        };

        _sessionService.StartSession(TopicId, "jack", 771, 42, "default", "Chat");
    }

    public void Dispose()
    {
        _streamService.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task DeleteTopic_RemovesThatConversationsFilesAndLeavesOthersAlone()
    {
        await _threads.SaveTopicAsync(new TopicMetadata(
            TopicId, 771, 42, "jack", "Chat", _time.GetUtcNow(), null, OwnerId: "fran", TenantId: "home"));
        var mine = await StoreAsync("771:42", "photo.png");
        var elsewhere = await StoreAsync("772:42", "other.png");

        await _hub.DeleteTopic("jack", TopicId, 771, 42);

        _store.Find(mine.Id).ShouldBeNull();
        _store.Find(elsewhere.Id).ShouldNotBeNull();
    }

    // What the agent's servers keep of the conversation goes with it, and only the agent can have
    // them drop it: it is told the conversation is gone once it is, after the stop that ends its turn.
    [Fact]
    public async Task DeleteTopic_TellsTheAgentTheConversationIsGone_OnceItIs()
    {
        await _threads.SaveTopicAsync(new TopicMetadata(
            TopicId, 771, 42, "jack", "Chat", _time.GetUtcNow(), null, OwnerId: "fran", TenantId: "home"));
        await _inbox.ReceiveAsync("agent", TimeSpan.Zero, CancellationToken.None);

        await _hub.DeleteTopic("jack", TopicId, 771, 42);

        var told = await _inbox.ReceiveAsync("agent", TimeSpan.Zero, CancellationToken.None);
        told.Select(item => item.Cancel?.ConversationGone).ShouldBe([false, true]);
        told[^1].Cancel!.ConversationId.ShouldBe("771:42");
        (await _threads.IsKnownAsync(new AgentKey("771:42", "jack"))).ShouldBeFalse();
    }

    // Left waiting, the model's question holds its call open over a conversation that is gone.
    [Fact]
    public async Task DeleteTopic_EndsTheQuestionItsTurnWasWaitingOn()
    {
        await _threads.SaveTopicAsync(new TopicMetadata(
            TopicId, 771, 42, "jack", "Chat", _time.GetUtcNow(), null, OwnerId: "fran", TenantId: "home"));
        var asked = _approvals.AskQuestionAsync(new AskQuestionParams
        {
            QuestionId = Guid.NewGuid().ToString("N"), ConversationId = "771:42", Question = "Which jam?"
        });
        _approvals.PendingQuestionsForTopic(TopicId).ShouldHaveSingleItem();

        await _hub.DeleteTopic("jack", TopicId, 771, 42);

        (await asked.WaitAsync(TimeSpan.FromSeconds(10))).Answer.ShouldBeNull();
    }

    private async Task<AttachmentReference> StoreAsync(string conversationId, string fileName)
    {
        using var content = new MemoryStream("bytes"u8.ToArray());
        return await _store.SaveAsync(
            new AgentKey(conversationId), "default", fileName, "image/png", content, CancellationToken.None);
    }
}