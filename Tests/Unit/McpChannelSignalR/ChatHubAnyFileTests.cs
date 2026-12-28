using Domain.Agents;
using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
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

// A file the model cannot read is no reason to refuse a message: the agent puts it in the sandbox
// and names it to the model, so the hub takes it whatever model the turn runs on.
public sealed class ChatHubAnyFileTests : IDisposable
{
    private const string TopicId = "topic-1";

    private static readonly AttachmentReference _photo = new()
    {
        Id = "7-42/abc",
        FileName = "photo.png",
        MediaType = "image/png",
        SizeBytes = 4
    };

    private readonly SessionService _sessionService = new();
    private readonly StreamService _streamService;
    private readonly ChannelInbox _inbox = new(new FakeTimeProvider());
    private readonly MutableAgentCatalog _catalog = new();
    private readonly ChatHub _hub;

    public ChatHubAnyFileTests()
    {
        _streamService = new StreamService(
            _sessionService,
            new Mock<IThreadStateStore>().Object,
            new Mock<IPushNotificationService>().Object,
            TimeProvider.System,
            NullLogger<StreamService>.Instance);

        _catalog.Replace([
            new AgentCatalogEntry(
                "jack", "Jack", null,
                DefaultModel: "text/only",
                PatchableModels: [new PatchableModel("sees/pictures", "Sees", [AttachmentKind.Image])],
                DefaultModelAttachmentKinds: [])
        ]);

        // The household runs jack as the agent registered it, on the same model.
        var households = new HouseholdSpacesAccounts();
        households.SavedAgents["home"] = new AgentsSection
        {
            Agents = [new HouseholdAgent { Id = "jack", Definition = new AgentDefinition
            {
                Id = "jack", Name = "Jack", Model = "text/only", McpServerEndpoints = []
            } }]
        };

        _hub = new ChatHub(
            _sessionService,
            _streamService,
            approvalService: null!,
            new ChannelNotificationEmitter(_inbox, DeliveryPolicy.Broadcast),
            _catalog,
            new Mock<IThreadStateStore>().Object,
            pushSubscriptionStore: null!,
            attachmentService: HubParts.NoUploads(),
            new Mock<IHubNotificationSender>().Object,
            new RetentionSettings(),
            new DictationSettings(), new VoiceModeSettings(), HubParts.Speech(),
            HubParts.Turns(_streamService, new ChannelNotificationEmitter(_inbox, DeliveryPolicy.Broadcast), new VouchingAccounts()),
            HubParts.News(_streamService, new Mock<IThreadStateStore>().Object, new Mock<IHubNotificationSender>().Object), new RecentSends(TimeProvider.System), new TopicBeginnings(TimeProvider.System),
            households,
            NullLogger<ChatHub>.Instance)
        {
            Context = new SignedInCaller()
        };

        _sessionService.StartSession(TopicId, "jack", 7, 42, "default", "Chat");
    }

    public void Dispose() => _streamService.Dispose();

    [Fact]
    public async Task AFileTheModelCannotRead_IsEmitted()
    {
        await ReceivedAsync();
        // An accepted send's stream stays open for the reply, which nothing here writes: the message
        // reaching the inbox is the send having been taken, and the stream is left then rather than
        // waited out. The bound is a hang's.
        using var hung = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var sending = SendAsync(configPatch: null, [_photo], hung.Token);
        var received = await _inbox.ReceiveAsync("channel-signalr", TimeSpan.FromMinutes(1), hung.Token);
        await hung.CancelAsync();

        (await sending).ShouldNotContain(c => !string.IsNullOrEmpty(c.Error));
        received.ShouldHaveSingleItem().Message!.Attachments.ShouldNotBeNull().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AnEnqueuedFileTheModelCannotRead_IsQueued()
    {
        _streamService.GetOrCreateStream(TopicId, "hola", "fran");
        _streamService.Hold(TopicId);

        await _hub.EnqueueMessage(TopicId, "look", null, null, [_photo]);

        (await _hub.GetQueue(TopicId)).Items.ShouldHaveSingleItem();
    }

    private Task<IReadOnlyList<ChannelInboxItem>> ReceivedAsync() =>
        _inbox.ReceiveAsync("channel-signalr", TimeSpan.Zero, CancellationToken.None);

    private async Task<List<ChatStreamMessage>> SendAsync(
        AgentConfigPatch? configPatch, IReadOnlyList<AttachmentReference>? attachments, CancellationToken left)
    {
        var chunks = new List<ChatStreamMessage>();
        await foreach (var chunk in _hub.SendMessage(TopicId, "look", null, configPatch, attachments, left))
        {
            chunks.Add(chunk);
        }

        return chunks;
    }
}