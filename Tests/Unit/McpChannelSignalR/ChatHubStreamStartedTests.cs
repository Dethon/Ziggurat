using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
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

// A person's message starts a stream every other browser on the topic should follow: a member
// reading a shared topic, the same person on their phone. Their clients resume a stream they are
// told started (StreamResumeEffect), replaying the message from the buffer; nothing told them, so
// a shared topic showed the other person's turn only after a reload.
public class ChatHubStreamStartedTests
{
    private const string TopicId = "topic-1";
    private const long ChatId = 7;
    private const long ThreadId = 42;

    private readonly SessionService _sessionService = new();
    private readonly Mock<IThreadStateStore> _store = new();
    private readonly Mock<IHubNotificationSender> _sender = new();
    private readonly StreamService _streamService;
    private readonly ApprovalService _approvalService;
    private readonly ChatHub _hub;

    public ChatHubStreamStartedTests()
    {
        var streamService = _streamService = new StreamService(
            _sessionService,
            new Mock<IThreadStateStore>().Object,
            new Mock<IPushNotificationService>().Object,
            TimeProvider.System,
            NullLogger<StreamService>.Instance);

        _approvalService = new ApprovalService(
            streamService,
            _sessionService,
            _store.Object,
            _sender.Object,
            new Mock<IPushNotificationService>().Object,
            new AccountConnections(),
            NullLogger<ApprovalService>.Instance);

        _hub = new ChatHub(
            _sessionService,
            streamService,
            _approvalService,
            new ChannelNotificationEmitter(new ChannelInbox(new FakeTimeProvider()), DeliveryPolicy.Broadcast),
            new Mock<IAgentCatalog>().Object,
            _store.Object,
            pushSubscriptionStore: null!,
            attachmentService: HubParts.NoUploads(),
            _sender.Object,
            new RetentionSettings(),
            new DictationSettings(), new VoiceModeSettings(), HubParts.Speech(),
            HubParts.Turns(streamService, new ChannelNotificationEmitter(new ChannelInbox(new FakeTimeProvider()), DeliveryPolicy.Broadcast), new VouchingAccounts()),
            HubParts.News(streamService, _store.Object, _sender.Object),
            new HouseholdSpacesAccounts(),
            NullLogger<ChatHub>.Instance)
        {
            Context = new SignedInCaller()
        };

        _sessionService.StartSession(TopicId, "jonas", ChatId, ThreadId, "default", "Chat");
    }

    private void GivenTheTopic(string owner, bool shared, bool archivedByHand = false) =>
        _store.Setup(s => s.GetTopicByChatIdAndThreadIdAsync("jonas", ChatId, ThreadId))
            .ReturnsAsync(new TopicMetadata(TopicId, ChatId, ThreadId, "jonas", "Chat", DateTimeOffset.UtcNow, null,
                OwnerId: owner, TenantId: "home", Shared: shared, ArchivedByHand: archivedByHand));

    private async Task SendAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var _ in _hub.SendMessage(TopicId, "hola", null, null, null, cts.Token))
        {
        }
    }

    [Fact]
    public async Task APersonsMessageInASharedTopic_TellsTheSpaceItsStreamStarted()
    {
        GivenTheTopic(owner: "marta", shared: true);

        await SendAsync();

        _sender.Verify(s => s.SendToGroupAsync(
            "space:home:default", "OnStreamStarted",
            It.Is<StreamStartedNotification>(n => n.TopicId == TopicId && n.SpaceSlug == "default"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // A private topic's activity is its owner's business: their other browsers and whoever sees
    // every conversation, never the space.
    [Fact]
    public async Task APersonsMessageInAPrivateTopic_TellsOnlyItsOwnerAndWhoeverSeesAll()
    {
        GivenTheTopic(owner: "fran", shared: false);

        await SendAsync();

        _sender.Verify(s => s.SendToGroupAsync(
            "space:home:default:user:fran", "OnStreamStarted", It.IsAny<StreamStartedNotification>(),
            It.IsAny<CancellationToken>()), Times.Once);
        _sender.Verify(s => s.SendToGroupAsync(
            "space:home:default", It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // The agent's write takes it out of the archive only as the turn ends, and a page with no row for a
    // topic cannot follow its stream: whoever's list it left is told it is back first.
    [Fact]
    public async Task APersonsMessageInATopicArchivedByHand_BringsItBackBeforeItsStreamIsTold()
    {
        GivenTheTopic(owner: "marta", shared: true, archivedByHand: true);
        _store.Setup(s => s.SetTopicArchivedAsync("home", "jonas", ChatId, TopicId, false))
            .ReturnsAsync(new TopicMetadata(TopicId, ChatId, ThreadId, "jonas", "Chat", DateTimeOffset.UtcNow, null,
                OwnerId: "marta", TenantId: "home", Shared: true));
        var told = new List<string>();
        _sender.Setup(s => s.SendToGroupAsync(
                "space:home:default", It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string method, object news, CancellationToken _) =>
                told.Add(news is TopicChangedNotification { Topic.ArchivedByHand: false } ? "back" : method))
            .Returns(Task.CompletedTask);

        await SendAsync();

        told.Where(news => news is "back" or "OnStreamStarted").ShouldBe(["back", "OnStreamStarted"]);
    }

    // What the other browsers draw the message as: the name the person sent it under, beside the
    // account id that says whose it is.
    [Fact]
    public async Task APersonsMessage_GoesOnTheStreamUnderTheNameTheySentItUnder()
    {
        GivenTheTopic(owner: "marta", shared: true);
        _hub.Context.Items[ChatHub.DisplayNameItem] = "Fran";

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var userMessage = await _hub.SendMessage(TopicId, "hola", null, null, null, cts.Token)
            .FirstAsync(m => m.UserMessage is not null, cts.Token);
        userMessage.UserMessage!.SenderId.ShouldBe("fran");
        userMessage.UserMessage.SenderName.ShouldBe("Fran");
    }

    // Two people sending in a shared topic at the same moment: the second send joins the stream the
    // first opened, and its browser reads that send's wire alone, so whatever the stream carried
    // before it subscribed was never shown there — Ana's page never showed Carlos's message, only the
    // reply to it, until a reload. A send joining a running stream is handed what it carried first.
    [Fact]
    public async Task ASendJoiningAStreamAlreadyRunning_IsHandedWhatItCarriedFirst()
    {
        GivenTheTopic(owner: "marta", shared: true);
        _streamService.GetOrCreateStream(TopicId, "vino", "carlos", CancellationToken.None);
        _streamService.TryIncrementPending(TopicId);
        await _streamService.WriteMessageAsync(TopicId, new ChatStreamMessage
        {
            Content = "vino", UserMessage = new UserMessageInfo("carlos", DateTimeOffset.UtcNow, "Carlos")
        });
        await _streamService.WriteMessageAsync(TopicId, new ChatStreamMessage { Content = "Apunt", MessageId = "m1" });

        var seen = new List<ChatStreamMessage>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var message in _hub.SendMessage(TopicId, "hola", null, null, null, cts.Token))
        {
            seen.Add(message);
            if (message.Content == "Apunt")
            {
                break;
            }
        }

        // Fran's own message waits in the queue behind Carlos's turn, and comes on the stream later.
        seen.Select(m => m.Content).ShouldBe(["vino", "Apunt"]);
    }

    // A page resuming a stream asks for its state, then for its wire: a message written between the
    // two was on neither, so the person who sent it at that moment was never shown there. The wire
    // starts with the people's messages the stream carried, which the page skips where it shows them.
    [Fact]
    public async Task AResumedStream_StartsWithThePeoplesMessagesItCarried()
    {
        GivenTheTopic(owner: "marta", shared: true);
        _streamService.GetOrCreateStream(TopicId, "vino", "carlos", CancellationToken.None);
        _streamService.TryIncrementPending(TopicId);
        await _streamService.WriteMessageAsync(TopicId, new ChatStreamMessage
        {
            Content = "vino", UserMessage = new UserMessageInfo("carlos", DateTimeOffset.UtcNow, "Carlos")
        });
        await _streamService.WriteMessageAsync(TopicId, new ChatStreamMessage { Content = "Apunt", MessageId = "m1" });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = await _hub.ResumeStream(TopicId, cts.Token).FirstAsync(cts.Token);

        first.UserMessage!.SenderId.ShouldBe("carlos");
        first.Content.ShouldBe("vino");
    }

    // Carlos opened a topic mid-reply: his page read the stream's state, then opened its wire, and the
    // 34 characters written between the two were on neither, missing from the middle of a word.
    [Fact]
    public async Task AResumedStream_StartsWithWhatTheStreamCarriedSinceThePageReadItsState()
    {
        GivenTheTopic(owner: "marta", shared: true);
        _streamService.GetOrCreateStream(TopicId, "cocido", "marta", CancellationToken.None);
        _streamService.TryIncrementPending(TopicId);
        await _streamService.WriteMessageAsync(TopicId, new ChatStreamMessage { Content = "Se llam", MessageId = "m1" });
        var seen = StreamSeen.Of(_streamService.GetStreamState(TopicId)!.BufferedMessages);
        await _streamService.WriteMessageAsync(TopicId, new ChatStreamMessage { Content = "aron vuelcos", MessageId = "m1" });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = await _hub.ResumeStreamFrom(TopicId, seen, cts.Token).FirstAsync(cts.Token);

        first.Content.ShouldBe("aron vuelcos");
    }

    // The card comes from the stream: a page joining, or loaded again, while the question waits is
    // handed it on its wire, under the id of the message the stream last wrote.
    [Fact]
    public async Task AResumedStream_CarriesTheQuestionsTheTopicStillWaitsOn()
    {
        GivenTheTopic(owner: "marta", shared: true);
        _streamService.GetOrCreateStream(TopicId, "mermelada", "marta", CancellationToken.None);
        _streamService.TryIncrementPending(TopicId);
        await _streamService.WriteMessageAsync(TopicId, new ChatStreamMessage { Content = "Una duda.", MessageId = "m1" });
        var seen = StreamSeen.Of(_streamService.GetStreamState(TopicId)!.BufferedMessages);
        const string conversationId = "7:42";
        _ = _approvalService.AskQuestionAsync(
            new AskQuestionParams { QuestionId = Guid.NewGuid().ToString("N"), ConversationId = conversationId, Question = "Which jam?" },
            new Account("home", "marta"));
        var answered = new AskQuestionParams
        {
            QuestionId = Guid.NewGuid().ToString("N"), ConversationId = conversationId, Question = "How many jars?"
        };
        _ = _approvalService.AskQuestionAsync(answered, new Account("home", "marta"));
        await _approvalService.AnswerQuestionAsync(answered.QuestionId, "Six");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = await _hub.ResumeStreamFrom(TopicId, seen, cts.Token).FirstAsync(cts.Token);

        first.Question.ShouldNotBeNull().Question.ShouldBe("Which jam?");
        first.MessageId.ShouldBe("m1");
    }
}