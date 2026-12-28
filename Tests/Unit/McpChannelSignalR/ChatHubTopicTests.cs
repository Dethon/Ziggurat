using Domain.Channels;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.WebChat;
using Mcp.Hosting;
using McpChannelSignalR.Attachments;
using McpChannelSignalR.Hubs;
using McpChannelSignalR.Services;
using McpChannelSignalR.Settings;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit.McpChannelSignalR.Fixtures;

namespace Tests.Unit.McpChannelSignalR;

// The hub's topic methods used to be unreachable from a unit test: the constructor took the
// channel-local concrete store, so every hub test passed it null and could exercise nothing that
// touched a topic. Depending on the interface is what makes these two calls testable at all.
public sealed class ChatHubTopicTests : IDisposable
{
    private readonly SessionService _sessionService = new();
    private readonly StreamService _streamService;
    private readonly Mock<IThreadStateStore> _store = new();
    private readonly Mock<IHubNotificationSender> _hubSender = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"attachments-{Guid.NewGuid():N}");
    private readonly SteppedWallClock _wall = new();
    private readonly ChatHub _hub;

    // The kitchen is a space of the caller's household, so joining it is joining it.
    private readonly HouseholdSpacesAccounts _households = new()
    {
        Saved = { ["home"] = new SpacesSection { Spaces = [HouseholdSpace.Default, HouseholdSpace.Default with { Slug = "kitchen", Name = "Kitchen" }] } }
    };

    public ChatHubTopicTests()
    {
        var attachmentSettings = new AttachmentSettings { StoragePath = _root };
        var time = new FakeTimeProvider();
        var attachments = new AttachmentService(
            attachmentSettings,
            new AttachmentTickets(attachmentSettings, time),
            new AttachmentStore(attachmentSettings, new RetentionSettings(), new FakeConversationLiveness(), time, NullLogger<AttachmentStore>.Instance),
            NullLogger<AttachmentService>.Instance);

        _streamService = new StreamService(
            _sessionService,
            new Mock<IThreadStateStore>().Object,
            new Mock<IPushNotificationService>().Object,
            TimeProvider.System,
            NullLogger<StreamService>.Instance);

        var approvals = new ApprovalService(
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
            approvals,
            new ChannelNotificationEmitter(new ChannelInbox(new FakeTimeProvider()), DeliveryPolicy.Broadcast),
            new Mock<IAgentCatalog>().Object,
            _store.Object,
            new Mock<IPushSubscriptionStore>().Object,
            attachments,
            _hubSender.Object,
            new RetentionSettings { PageSize = 2 },
            new DictationSettings(), new VoiceModeSettings(), HubParts.Speech(),
            HubParts.Turns(_streamService, new ChannelNotificationEmitter(new ChannelInbox(new FakeTimeProvider()), DeliveryPolicy.Broadcast), new VouchingAccounts()),
            HubParts.News(_streamService, _store.Object, _hubSender.Object), new RecentSends(TimeProvider.System), new TopicBeginnings(_wall),
            _households,
            NullLogger<ChatHub>.Instance)
        {
            Context = new SignedInCaller(),
            Groups = new Mock<IGroupManager>().Object
        };

        // A page call nobody scripted still has to come back with something usable, or a test
        // about the cursor fails inside the live-stream reporting that runs after it.
        _store.Setup(s => s.GetTopicPageAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TopicViewer>(), It.IsAny<string?>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<TopicFilter?>()))
            .ReturnsAsync(new TopicPage([], null));
    }

    // A new topic is the conversation its own id names, and it is the caller's: whose it is was
    // settled when the connection arrived, whatever the browser's copy says.
    [Fact]
    public async Task SaveTopic_ANewTopic_IsWrittenThroughTheTopicStoreAsTheCallers()
    {
        var identity = ConversationIdGenerator.CreateFor("topic-1");
        var topic = new TopicMetadata(
            "topic-1", identity.ChatId, identity.ThreadId, "jack", "Chat",
            new DateTimeOffset(2026, 8, 12, 0, 0, 0, TimeSpan.Zero), null, OwnerId: "someone-else", Shared: true);

        await _hub.SaveTopic(topic);

        var saved = Saved();
        saved.ShouldBe(topic with
        {
            OwnerId = "fran",
            TenantId = "home",
            Shared = false,
            OwnerName = "fran",
            CreatedAt = saved.CreatedAt
        });
    }

    // When a topic began is its place in every list until somebody moves it, and the browser's clock is not the
    // server's: a slow one would open a conversation under older ones, a fast one keep it over newer ones.
    [Fact]
    public async Task SaveTopic_ANewTopic_BeganWhenTheHubSaysItDid()
    {
        var identity = ConversationIdGenerator.CreateFor("topic-1");
        var now = _wall.GetUtcNow();

        await _hub.SaveTopic(new TopicMetadata(
            "topic-1", identity.ChatId, identity.ThreadId, "jack", "Chat", now.AddHours(1), null));

        Saved().CreatedAt.ShouldBe(now);
    }

    // A machine's clock is set back now and then, and a conversation begun just after would open under the one
    // begun just before, for good.
    [Fact]
    public async Task SaveTopic_OneBegunAfterTheClockWasSetBack_StandsOverTheOneBegunBefore()
    {
        await BeginAsync("topic-1");
        _wall.StepWall(TimeSpan.FromSeconds(-1));
        await BeginAsync("topic-2");

        var begun = _store.Invocations.Where(i => i.Method.Name == nameof(IThreadStateStore.SaveTopicAsync))
            .Select(i => (TopicMetadata)i.Arguments[0]!).ToList();
        begun.OrderByDescending(topic => topic.Place).Select(topic => topic.TopicId).ShouldBe(["topic-2", "topic-1"]);
    }

    private Task BeginAsync(string topicId)
    {
        var identity = ConversationIdGenerator.CreateFor(topicId);
        return _hub.SaveTopic(new TopicMetadata(
            topicId, identity.ChatId, identity.ThreadId, "jack", "Chat", DateTimeOffset.UnixEpoch, null));
    }

    private TopicMetadata Saved() => (TopicMetadata)_store.Invocations
        .Where(i => i.Method.Name == nameof(IThreadStateStore.SaveTopicAsync)).ShouldHaveSingleItem().Arguments[0]!;

    // A topic last driven by voice or a schedule has counters the browser never saw, so the
    // client's copy is stale by design. The hub reads the stored topic and takes only the name;
    // everything the server owns — counters, last write, snippet — survives the rename.
    [Fact]
    public async Task SaveTopic_ForAStoredTopic_TakesOnlyTheNameFromTheClient()
    {
        var stored = new TopicMetadata(
            "topic-1", 7, 42, "jack", "Chat",
            new DateTimeOffset(2026, 8, 10, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 8, 12, 9, 0, 0, TimeSpan.Zero),
            LastMessageSnippet: "the latest reply", MessageCount: 9, ReadPosition: 4, TenantId: "home");
        _store.Setup(s => s.GetTopicAsync("home", "jack", 7, "topic-1")).ReturnsAsync(stored);
        var stale = stored with
        {
            Name = "Renamed",
            LastMessageAt = null,
            LastMessageSnippet = null,
            MessageCount = 2,
            ReadPosition = 2
        };

        _store.Setup(s => s.SetTopicNameAsync("home", "jack", 7, "topic-1", "Renamed")).ReturnsAsync(stored with { Name = "Renamed" });

        await _hub.SaveTopic(stale);

        _store.Verify(s => s.SetTopicNameAsync("home", "jack", 7, "topic-1", "Renamed"), Times.Once);
        _store.Verify(s => s.SaveTopicAsync(It.IsAny<TopicMetadata>()), Times.Never);
    }

    // The page size belongs to the retention policy, not to whoever is asking, so the ordinary
    // sidebar asks for nothing and gets what the operator configured.
    [Fact]
    public async Task GetTopicPage_WithNoPageSizeAsked_UsesTheConfiguredOne()
    {
        _store.Setup(s => s.GetTopicPageAsync("jack", "kitchen", It.IsAny<TopicViewer>(), null, 2, false, It.IsAny<IReadOnlyList<string>?>(), It.IsAny<TopicFilter?>()))
            .ReturnsAsync(new TopicPage([], "42"));

        var page = await _hub.GetTopicPage("jack", "kitchen");

        page.NextCursor.ShouldBe("42");
    }

    // The client used to ask about every topic one at a time to find this out, which is the
    // second unbounded fan-out on start-up after history loading.
    [Fact]
    public async Task GetTopicPage_SaysWhichOfItsTopicsHaveAReplyInFlight()
    {
        _store.Setup(s => s.GetTopicPageAsync("jack", "kitchen", It.IsAny<TopicViewer>(), null, 2, false, It.IsAny<IReadOnlyList<string>?>(), It.IsAny<TopicFilter?>()))
            .ReturnsAsync(new TopicPage([Topic("busy"), Topic("quiet")], null));
        _streamService.GetOrCreateStream("busy", "prompt", "fran");

        var page = await _hub.GetTopicPage("jack", "kitchen");

        page.LiveTopicIds.ShouldBe(["busy"]);
    }

    [Fact]
    public async Task GetRankedTopicPage_IsTheConfiguredSize_AndSaysWhichOfItsTopicsHaveAReplyInFlight()
    {
        _store.Setup(s => s.GetRankedTopicPageAsync(
                "jack", "kitchen", It.IsAny<TopicViewer>(), "7:a", 2, It.IsAny<IReadOnlyList<string>?>(), TopicFilter.Mine))
            .ReturnsAsync(new TopicPage([Topic("busy"), Topic("quiet")], "8:b"));
        _streamService.GetOrCreateStream("busy", "prompt", "fran");

        var page = await _hub.GetRankedTopicPage("jack", "kitchen", "7:a", TopicFilter.Mine);

        page.NextCursor.ShouldBe("8:b");
        page.LiveTopicIds.ShouldBe(["busy"]);
    }

    private static TopicMetadata Topic(string topicId) => new(
        topicId, 7, 42, "jack", topicId, new DateTimeOffset(2026, 8, 12, 0, 0, 0, TimeSpan.Zero), null, TenantId: "home");

    // The delete used to succeed and say nothing, so a second tab kept showing a row for a
    // conversation that no longer existed. Pagination makes that worse: the row will never be
    // refetched away, because paging only ever fetches backwards.
    [Fact]
    public async Task DeleteTopic_TellsTheSpaceTheTopicIsGone()
    {
        await _hub.JoinSpace("kitchen");

        await _hub.DeleteTopic("jack", "topic-1", 7, 42);

        _hubSender.Verify(s => s.SendToGroupAsync(
            "space:home:kitchen",
            "OnTopicChanged",
            It.Is<TopicChangedNotification>(n =>
                n.ChangeType == TopicChangeType.Deleted && n.TopicId == "topic-1"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    public void Dispose()
    {
        _streamService.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}