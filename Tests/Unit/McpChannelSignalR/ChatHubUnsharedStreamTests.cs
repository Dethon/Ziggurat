using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.WebChat;
using Domain.Security;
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

// Ana made a topic private while its reply streamed on Carlos's page: his list was told, but the hub
// kept sending him the reply as it was written. A reply stops reaching a person the moment they may no
// longer see its topic.
public class ChatHubUnsharedStreamTests
{
    private const string TopicId = "topic-1";
    private const long ChatId = 7;
    private const long ThreadId = 42;

    private readonly SessionService _sessions = new();
    private readonly Mock<IThreadStateStore> _store = new();
    private readonly StreamService _streams;
    private TopicMetadata _topic = new(TopicId, ChatId, ThreadId, "jonas", "Cena", DateTimeOffset.UtcNow, null,
        OwnerId: "ana", TenantId: "home", Shared: true);

    // What happens between the store reading the topic, once, and the reader hearing what it read.
    private Func<Task>? _onceRead;

    public ChatHubUnsharedStreamTests()
    {
        _streams = new StreamService(_sessions, _store.Object, new Mock<IPushNotificationService>().Object,
            TimeProvider.System,
            NullLogger<StreamService>.Instance);
        _store.Setup(s => s.GetTopicByChatIdAndThreadIdAsync("jonas", ChatId, ThreadId)).Returns(async () =>
        {
            var asRead = _topic;
            if (Interlocked.Exchange(ref _onceRead, null) is { } then)
            {
                await then();
            }

            return asRead;
        });
        _store.Setup(s => s.GetTopicAsync("home", "jonas", ChatId, TopicId)).ReturnsAsync(() => _topic);
        _store.Setup(s => s.SetTopicSharedAsync("home", "jonas", ChatId, TopicId, It.IsAny<bool>()))
            .ReturnsAsync((string _, string _, long _, string _, bool shared) => _topic = _topic with { Shared = shared });
        _sessions.StartSession(TopicId, "jonas", ChatId, ThreadId, "default", "Cena");
    }

    private ChatHub HubOf(string userId)
    {
        var caller = new SignedInCaller();
        caller.Items[ChatHub.AccountItem] = new ForwardedAccount(userId, "home", ["member"], SessionId: $"session-{userId}");
        return new ChatHub(
            _sessions, _streams,
            new ApprovalService(_streams, _sessions, _store.Object, new Mock<IHubNotificationSender>().Object,
                new Mock<IPushNotificationService>().Object, new AccountConnections(), NullLogger<ApprovalService>.Instance),
            new ChannelNotificationEmitter(new ChannelInbox(new FakeTimeProvider()), DeliveryPolicy.Broadcast),
            new Mock<IAgentCatalog>().Object, _store.Object, pushSubscriptionStore: null!, attachmentService: HubParts.NoUploads(),
            new Mock<IHubNotificationSender>().Object, new RetentionSettings(), new DictationSettings(), new VoiceModeSettings(), HubParts.Speech(),
            HubParts.Turns(_streams, new ChannelNotificationEmitter(new ChannelInbox(new FakeTimeProvider()), DeliveryPolicy.Broadcast), new VouchingAccounts()),
            HubParts.News(_streams, _store.Object, new Mock<IHubNotificationSender>().Object), new RecentSends(TimeProvider.System), new TopicBeginnings(TimeProvider.System),
            new HouseholdSpacesAccounts(), NullLogger<ChatHub>.Instance)
        {
            Context = caller
        };
    }

    [Fact]
    public async Task ATopicMadePrivateWhileItsReplyStreams_StopsReachingTheOthersPage()
    {
        await StartReplyAsync("vino");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var carlos = HubOf("carlos").ResumeStream(TopicId, cts.Token).GetAsyncEnumerator(cts.Token);
        (await carlos.MoveNextAsync()).ShouldBeTrue();

        await _streams.WriteMessageAsync(TopicId, new ChatStreamMessage { Content = "Antes", MessageId = "m1" });
        (await carlos.MoveNextAsync()).ShouldBeTrue();
        carlos.Current.Content.ShouldBe("Antes");

        await HubOf("ana").SetTopicShared("jonas", ChatId, TopicId, shared: false);
        await _streams.WriteMessageAsync(TopicId, new ChatStreamMessage { Content = "Después", MessageId = "m1" });

        (await carlos.MoveNextAsync()).ShouldBeFalse();
    }

    // The page asked while the topic was still shared, and was answered as it stopped being so.
    [Theory]
    [InlineData("a page following the reply")]
    [InlineData("an installed page following the reply")]
    [InlineData("an installed page sending behind the reply")]
    [InlineData("an installed page, the reply over since and another started")]
    public async Task ATopicMadePrivateAsAPageAsksForItsReply_ShowsThatPageNothingOfIt(string asking)
    {
        await StartReplyAsync("vino");
        _onceRead = async () =>
        {
            await HubOf("ana").SetTopicShared("jonas", ChatId, TopicId, shared: false);
            if (asking.EndsWith("another started"))
            {
                _streams.CancelStream(TopicId);
                await StartReplyAsync("queso");
            }
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var hub = HubOf("carlos");
        await using var carlos = (asking switch
        {
            "a page following the reply" =>
                hub.ResumeStreamFrom(TopicId, StreamSeen.NothingOf(_streams.GetStreamState(TopicId)!.Stream!.Value), cts.Token),
            "an installed page sending behind the reply" => hub.SendMessage(TopicId, "pan", "c-1", null, null, cts.Token),
            _ => hub.ResumeStream(TopicId, cts.Token)
        }).GetAsyncEnumerator(cts.Token);

        var next = carlos.MoveNextAsync().AsTask();
        await Eventually.Until(() => _onceRead is null && !_topic.Shared, "the topic is made private");
        await _streams.WriteMessageAsync(TopicId, new ChatStreamMessage { Content = "Después", MessageId = "m1" });

        (await next).ShouldBeFalse();
    }

    [Fact]
    public async Task ATopicMadePrivateAsAPersonsRightToSendIsAsked_TakesNoMessageOfTheirs()
    {
        _onceRead = () => HubOf("ana").SetTopicShared("jonas", ChatId, TopicId, shared: false);

        var receipt = await HubOf("carlos").SendTurn(new TurnRequest(TopicId, "c-1", "pan")).SingleAsync();

        receipt.Refusal.ShouldBe(TopicRefusals.NoSuchConversation);
        _streams.IsStreaming(TopicId).ShouldBeFalse();
    }

    // The reply so far comes with the state too, which a page reads first.
    [Fact]
    public async Task ATopicMadePrivateAsAPageAsksWhereItsReplyIs_TellsThatPageNothingOfIt()
    {
        await StartReplyAsync("vino");
        _onceRead = () => HubOf("ana").SetTopicShared("jonas", ChatId, TopicId, shared: false);

        await Should.ThrowAsync<HubException>(() => HubOf("carlos").GetStreamState(TopicId));

        _onceRead.ShouldBeNull();
        (await HubOf("ana").GetStreamState(TopicId))!.BufferedMessages.ShouldHaveSingleItem().Content.ShouldBe("vino");
    }

    private Task StartReplyAsync(string asked)
    {
        _streams.GetOrCreateStream(TopicId, asked, "ana");
        _streams.Hold(TopicId);
        return _streams.WriteMessageAsync(TopicId, new ChatStreamMessage
        {
            Content = asked, UserMessage = new UserMessageInfo("ana", DateTimeOffset.UtcNow, "Ana")
        });
    }
}