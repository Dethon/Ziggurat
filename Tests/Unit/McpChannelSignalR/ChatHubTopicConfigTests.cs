using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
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

// Who may pick a topic's model is held by ChatHubTopicVisibilityTests; these are what a pick says and
// when it is refused whoever asks.
public class ChatHubTopicConfigTests
{
    private const string TopicId = "topic-1";
    private const long ChatId = 7;
    private const long ThreadId = 42;

    private readonly Mock<IThreadStateStore> _store = new();
    private readonly Mock<IHubNotificationSender> _sender = new();
    private readonly StreamService _streams;
    private readonly ChatHub _hub;

    public ChatHubTopicConfigTests()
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

    private static readonly AgentConfigPatch _pick = new() { Model = "z-ai/glm-5.2", ReasoningEffort = "high" };

    private void GivenStored(bool shared = false)
    {
        var stored = new TopicMetadata(
            TopicId, ChatId, ThreadId, "jonas", "Cena", DateTimeOffset.UtcNow, null, OwnerId: "fran", TenantId: "home",
            Shared: shared);
        _store.Setup(s => s.GetTopicAsync("home", "jonas", ChatId, TopicId)).ReturnsAsync(stored);
        _store.Setup(s => s.SetTopicConfigAsync("home", "jonas", ChatId, TopicId, It.IsAny<AgentConfigPatch?>()))
            .ReturnsAsync((string _, string _, long _, string _, AgentConfigPatch? patch) => stored with { ConfigPatch = patch });
    }

    // Every page showing the conversation, the picker's own among them, draws what it now runs on.
    [Theory]
    [InlineData(true, "space:home:default")]
    [InlineData(false, "space:home:default:user:fran")]
    public async Task SetTopicConfig_TellsWhoeverMaySeeTheTopic(bool shared, string group)
    {
        GivenStored(shared);

        await _hub.SetTopicConfig("jonas", ChatId, TopicId, _pick);

        _store.Verify(s => s.SetTopicConfigAsync("home", "jonas", ChatId, TopicId, _pick));
        _sender.Verify(s => s.SendToGroupAsync(
            group, "OnTopicChanged",
            It.Is<TopicChangedNotification>(n => n.ChangeType == TopicChangeType.Updated
                                                 && n.TopicId == TopicId
                                                 && n.Topic!.ConfigPatch == _pick),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // A pick naming neither half is no pick: the record says the agent's own, not an empty override.
    [Fact]
    public async Task SetTopicConfig_APickOfNothing_IsStoredAsNone()
    {
        GivenStored();

        await _hub.SetTopicConfig("jonas", ChatId, TopicId, new AgentConfigPatch());

        _store.Verify(s => s.SetTopicConfigAsync("home", "jonas", ChatId, TopicId, null));
    }

    [Fact]
    public async Task SetTopicConfig_ATopicThatIsGone_IsRefused()
    {
        var refused = await Should.ThrowAsync<HubException>(() => _hub.SetTopicConfig("jonas", ChatId, TopicId, _pick));

        refused.Message.ShouldBe(TopicRefusals.NoSuchConversation);
    }

    [Fact]
    public async Task SetTopicConfig_ATopicDeletedMeanwhile_IsRefusedAndToldToNobody()
    {
        GivenStored();
        _store.Setup(s => s.SetTopicConfigAsync("home", "jonas", ChatId, TopicId, _pick)).ReturnsAsync((TopicMetadata?)null);

        var refused = await Should.ThrowAsync<HubException>(() => _hub.SetTopicConfig("jonas", ChatId, TopicId, _pick));

        refused.Message.ShouldBe(TopicRefusals.NoSuchConversation);
        _sender.VerifyNoOtherCalls();
    }
}