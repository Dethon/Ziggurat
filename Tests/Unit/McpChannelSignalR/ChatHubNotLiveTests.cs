using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.WebChat;
using Mcp.Hosting;
using McpChannelSignalR.Hubs;
using McpChannelSignalR.Services;
using McpChannelSignalR.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;
using Tests.Unit.McpChannelSignalR.Fixtures;

namespace Tests.Unit.McpChannelSignalR;

// A hub call answers or says it was not live (ADR 0004). Emitting reports whether anyone was
// listening, and on this side "nobody" means the agent's pump is gone — a channel server that
// restarted, or an agent in reconnect backoff. Discarding that answer left the browser streaming
// a reply that could never arrive, with nothing in the log either.
public class ChatHubNotLiveTests
{
    private const string TopicId = "topic-1";

    private readonly SessionService _sessionService = new();
    private readonly StreamService _streamService;
    private readonly ChannelInbox _inbox = new(new FakeTimeProvider());
    private readonly ChatHub _hub;

    public ChatHubNotLiveTests()
    {
        _streamService = new StreamService(
            _sessionService,
            new Mock<IThreadStateStore>().Object,
            new Mock<IPushNotificationService>().Object,
            TimeProvider.System,
            NullLogger<StreamService>.Instance);

        // Nobody ever polls this inbox, so every emit reports "not live" — the cold-restart shape.
        _hub = new ChatHub(
            _sessionService,
            _streamService,
            approvalService: null!,
            new ChannelNotificationEmitter(_inbox, DeliveryPolicy.Broadcast),
            new Mock<IAgentCatalog>().Object,
            new Mock<IThreadStateStore>().Object,
            pushSubscriptionStore: null!,
            attachmentService: HubParts.NoUploads(),
            new Mock<IHubNotificationSender>().Object,
            new RetentionSettings(),
            new DictationSettings(), new VoiceModeSettings(), HubParts.Speech(),
            HubParts.Turns(_streamService, new ChannelNotificationEmitter(_inbox, DeliveryPolicy.Broadcast), new VouchingAccounts()),
            HubParts.News(_streamService, new Mock<IThreadStateStore>().Object, new Mock<IHubNotificationSender>().Object), new RecentSends(TimeProvider.System), new TopicBeginnings(TimeProvider.System),
            new HouseholdSpacesAccounts(),
            NullLogger<ChatHub>.Instance)
        {
            Context = new SignedInCaller()
        };

        _sessionService.StartSession(TopicId, "jack", 7, 42, "default", "Chat");
    }

    [Fact]
    public async Task SendMessage_TheEmitReachedNobody_EndsTheStreamWithAnError()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var chunks = new List<ChatStreamMessage>();

        await foreach (var chunk in _hub.SendMessage(TopicId, "hola", null, null, null, cts.Token))
        {
            chunks.Add(chunk);
        }

        chunks.ShouldContain(chunk => !string.IsNullOrEmpty(chunk.Error) && chunk.IsComplete);
        _streamService.IsStreaming(TopicId).ShouldBeFalse();
    }

    // A queued message is sent once the running turn ends, with no hub call in hand: finding nobody
    // listening then, it ends the stream as a live send does rather than leaving it pending.
    [Fact]
    public async Task EnqueueMessage_TheEmitAtDispatchReachedNobody_TellsTheStreamInsteadOfLeavingItPending()
    {
        using var dispatcher = new QueueDispatcher(
            _streamService,
            HubParts.Turns(_streamService, new ChannelNotificationEmitter(_inbox, DeliveryPolicy.Broadcast), new VouchingAccounts()),
            HubParts.News(_streamService, new Mock<IThreadStateStore>().Object, new Mock<IHubNotificationSender>().Object),
            NullLogger<QueueDispatcher>.Instance);
        await dispatcher.StartAsync(CancellationToken.None);
        var channel = _streamService.GetOrCreateStream(TopicId, "hola", "fran");
        _streamService.Hold(TopicId);
        var subscription = channel.Subscribe();

        // True, not false: false is the client's signal to open a *second* stream, which would send
        // the same prompt again over a channel that already took it.
        (await _hub.EnqueueMessage(TopicId, "y esto", null, null)).ShouldBeTrue();
        await _streamService.WriteReplyAsync(new SendReplyParams
        {
            ConversationId = "7:42", Content = "hola answered", ContentType = ReplyContentType.Text, IsComplete = true
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var received = new List<ChatStreamMessage>();
        try
        {
            await foreach (var chunk in subscription.ReadAllAsync(cts.Token))
            {
                received.Add(chunk);
            }
        }
        catch (OperationCanceledException)
        {
            // The stream never ended: the assertion below reports it.
        }

        received.ShouldContain(chunk => !string.IsNullOrEmpty(chunk.Error) && chunk.IsComplete);
        _streamService.IsStreaming(TopicId).ShouldBeFalse();
    }

    [Fact]
    public async Task SendMessage_TheEmitReachedNobody_LogsIt()
    {
        var warnings = CapturingLoggerProvider.ForLevel(LogLevel.Warning);
        using var factory = LoggerFactory.Create(builder => builder.AddProvider(warnings));
        var hub = new ChatHub(
            _sessionService,
            _streamService,
            approvalService: null!,
            new ChannelNotificationEmitter(_inbox, DeliveryPolicy.Broadcast),
            new Mock<IAgentCatalog>().Object,
            new Mock<IThreadStateStore>().Object,
            pushSubscriptionStore: null!,
            attachmentService: HubParts.NoUploads(),
            new Mock<IHubNotificationSender>().Object,
            new RetentionSettings(),
            new DictationSettings(), new VoiceModeSettings(), HubParts.Speech(),
            HubParts.Turns(
                _streamService, new ChannelNotificationEmitter(_inbox, DeliveryPolicy.Broadcast), new VouchingAccounts()),
            HubParts.News(_streamService, new Mock<IThreadStateStore>().Object, new Mock<IHubNotificationSender>().Object), new RecentSends(TimeProvider.System), new TopicBeginnings(TimeProvider.System),
            new HouseholdSpacesAccounts(),
            factory.CreateLogger<ChatHub>())
        {
            Context = new SignedInCaller()
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var _ in hub.SendMessage(TopicId, "hola", null, null, null, cts.Token))
        {
        }

        warnings.Messages.ShouldContain(message => message.Contains(TopicId) || message.Contains("7:42"));
    }
}