using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.WebChat;
using Mcp.Hosting;
using McpChannelSignalR.Hubs;
using McpChannelSignalR.Services;
using McpChannelSignalR.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Tests.Unit.McpChannelSignalR.Fixtures;

namespace Tests.Unit.McpChannelSignalR;

// A rename reaches whoever has the topic on screen, as sharing it does: Ana renamed a topic she shares
// with Carlos and his list and header kept the old name until the next reply ended there — forever, on
// a topic nobody wrote in again.
public class ChatHubRenameTopicTests
{
    private const string TopicId = "topic-1";
    private const long ChatId = 7;
    private const long ThreadId = 42;

    private readonly Mock<IThreadStateStore> _store = new();
    private readonly Mock<IHubNotificationSender> _sender = new();
    private readonly ChatHub _hub;

    public ChatHubRenameTopicTests()
    {
        var sessions = new SessionService();
        var streams = new StreamService(sessions, new Mock<IThreadStateStore>().Object, new Mock<IPushNotificationService>().Object,
            TimeProvider.System,
            NullLogger<StreamService>.Instance);
        var emitter = new ChannelNotificationEmitter(new ChannelInbox(new FakeTimeProvider()), DeliveryPolicy.Broadcast);
        _hub = new ChatHub(
            sessions,
            streams,
            approvalService: null!,
            emitter,
            new Mock<IAgentCatalog>().Object,
            _store.Object,
            pushSubscriptionStore: null!,
            attachmentService: HubParts.NoUploads(),
            _sender.Object,
            new RetentionSettings(),
            new DictationSettings(), new VoiceModeSettings(), HubParts.Speech(),
            HubParts.Turns(streams, emitter, new VouchingAccounts()),
            HubParts.News(streams, _store.Object, _sender.Object), new RecentSends(TimeProvider.System), new TopicBeginnings(TimeProvider.System),
            new HouseholdSpacesAccounts(),
            NullLogger<ChatHub>.Instance)
        {
            Context = new SignedInCaller()
        };
    }

    private TopicMetadata Stored(bool shared) =>
        new(TopicId, ChatId, ThreadId, "jonas", "Cena", DateTimeOffset.UtcNow, null, OwnerId: "fran", TenantId: "home",
            Shared: shared);

    [Fact]
    public async Task RenamingASharedTopic_TellsTheSpace()
    {
        var stored = Stored(shared: true);
        _store.Setup(s => s.GetTopicAsync("home", "jonas", ChatId, TopicId)).ReturnsAsync(stored);
        _store.Setup(s => s.SetTopicNameAsync("home", "jonas", ChatId, TopicId, "Cena del sábado")).ReturnsAsync(stored with { Name = "Cena del sábado" });

        await _hub.SaveTopic(stored with { Name = "Cena del sábado" });

        _sender.Verify(s => s.SendToGroupAsync(
            "space:home:default", "OnTopicChanged",
            It.Is<TopicChangedNotification>(n => n.TopicId == TopicId && n.Topic!.Name == "Cena del sábado"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // A private topic's name is its owner's business: their other devices and whoever sees all.
    [Fact]
    public async Task RenamingAPrivateTopic_TellsOnlyItsOwnerAndWhoeverSeesAll()
    {
        var stored = Stored(shared: false);
        _store.Setup(s => s.GetTopicAsync("home", "jonas", ChatId, TopicId)).ReturnsAsync(stored);
        _store.Setup(s => s.SetTopicNameAsync("home", "jonas", ChatId, TopicId, "Mío")).ReturnsAsync(stored with { Name = "Mío" });

        await _hub.SaveTopic(stored with { Name = "Mío" });

        _sender.Verify(s => s.SendToGroupAsync(
            "space:home:default:user:fran", "OnTopicChanged", It.IsAny<TopicChangedNotification>(),
            It.IsAny<CancellationToken>()), Times.Once);
        _sender.Verify(s => s.SendToGroupAsync(
            "space:home:default", It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}