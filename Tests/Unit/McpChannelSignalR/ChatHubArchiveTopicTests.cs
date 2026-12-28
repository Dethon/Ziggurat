using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.WebChat;
using Mcp.Hosting;
using McpChannelSignalR.Hubs;
using McpChannelSignalR.Services;
using McpChannelSignalR.Settings;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;
using Tests.Unit.McpChannelSignalR.Fixtures;

namespace Tests.Unit.McpChannelSignalR;

// Who may archive a topic is held by ChatHubTopicVisibilityTests; these are what archiving says and
// when it is refused whoever asks.
public class ChatHubArchiveTopicTests
{
    private const string TopicId = "topic-1";
    private const long ChatId = 7;
    private const long ThreadId = 42;

    private readonly Mock<IThreadStateStore> _store = new();
    private readonly Mock<IHubNotificationSender> _sender = new();
    private readonly StreamService _streams;
    private readonly ChatHub _hub;

    public ChatHubArchiveTopicTests()
    {
        var sessions = new SessionService();
        _streams = new StreamService(sessions, new Mock<IThreadStateStore>().Object, new Mock<IPushNotificationService>().Object,
            TimeProvider.System,
            NullLogger<StreamService>.Instance);
        var emitter = new ChannelNotificationEmitter(new ChannelInbox(new FakeTimeProvider()), DeliveryPolicy.Broadcast);
        _hub = new ChatHub(
            sessions,
            _streams,
            approvalService: null!,
            emitter,
            new Mock<IAgentCatalog>().Object,
            _store.Object,
            pushSubscriptionStore: null!,
            attachmentService: HubParts.NoUploads(),
            _sender.Object,
            new RetentionSettings(),
            new DictationSettings(), new VoiceModeSettings(), HubParts.Speech(),
            HubParts.Turns(_streams, emitter, new VouchingAccounts()),
            HubParts.News(_streams, _store.Object, _sender.Object), new RecentSends(TimeProvider.System), new TopicBeginnings(TimeProvider.System),
            new HouseholdSpacesAccounts(),
            NullLogger<ChatHub>.Instance)
        {
            Context = new SignedInCaller()
        };
    }

    private TopicMetadata GivenStored(bool shared = false)
    {
        var stored = new TopicMetadata(
            TopicId, ChatId, ThreadId, "jonas", "Cena", DateTimeOffset.UtcNow, null, OwnerId: "fran", TenantId: "home",
            Shared: shared);
        _store.Setup(s => s.GetTopicAsync("home", "jonas", ChatId, TopicId)).ReturnsAsync(stored);
        _store.Setup(s => s.SetTopicArchivedAsync("home", "jonas", ChatId, TopicId, It.IsAny<bool>()))
            .ReturnsAsync((string _, string _, long _, string _, bool archived) => stored with { ArchivedByHand = archived });
        return stored;
    }

    // Every list holding its row lets it go, or takes it back, without a reload. Told as any change to a
    // topic is, since an installed page throws on a kind of change it does not know.
    [Theory]
    [InlineData(true, "space:home:default", true)]
    [InlineData(true, "space:home:default", false)]
    [InlineData(false, "space:home:default:user:fran", true)]
    public async Task SetTopicArchived_TellsWhoeverMaySeeTheTopic(bool shared, string group, bool archived)
    {
        GivenStored(shared);

        await _hub.SetTopicArchived("jonas", ChatId, TopicId, archived);

        _sender.Verify(s => s.SendToGroupAsync(
            group, "OnTopicChanged",
            It.Is<TopicChangedNotification>(n => n.ChangeType == TopicChangeType.Updated
                                                 && n.TopicId == TopicId
                                                 && n.Topic!.ArchivedByHand == archived),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SetTopicArchived_ATopicThatIsGone_IsRefused()
    {
        var refused = await Should.ThrowAsync<HubException>(() => _hub.SetTopicArchived("jonas", ChatId, TopicId, true));

        refused.Message.ShouldBe(TopicRefusals.NoSuchConversation);
    }

    // Deleted between the hub's look and the store's: nothing is announced back into anybody's list.
    [Fact]
    public async Task SetTopicArchived_ATopicDeletedMeanwhile_IsRefusedAndToldToNobody()
    {
        GivenStored();
        _store.Setup(s => s.SetTopicArchivedAsync("home", "jonas", ChatId, TopicId, true)).ReturnsAsync((TopicMetadata?)null);

        var refused = await Should.ThrowAsync<HubException>(() => _hub.SetTopicArchived("jonas", ChatId, TopicId, true));

        refused.Message.ShouldBe(TopicRefusals.NoSuchConversation);
        _sender.VerifyNoOtherCalls();
    }

    // The reply's end is a write, which would bring it straight back.
    [Fact]
    public async Task SetTopicArchived_WhileAReplyIsWritten_IsRefused()
    {
        GivenStored();
        _streams.GetOrCreateStream(TopicId, "hi", "fran");

        var refused = await Should.ThrowAsync<HubException>(() => _hub.SetTopicArchived("jonas", ChatId, TopicId, true));

        refused.Message.ShouldBe(TopicRefusals.ReplyRunning);
        _store.Verify(
            s => s.SetTopicArchivedAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<bool>()),
            Times.Never);
    }
}