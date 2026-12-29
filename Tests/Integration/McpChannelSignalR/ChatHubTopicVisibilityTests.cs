using System.Collections.Concurrent;
using Domain.Agents;
using Domain.Channels;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.WebChat;
using Domain.Security;
using Infrastructure.Conversations;
using Infrastructure.StateManagers;
using Mcp.Hosting;
using McpChannelSignalR.Attachments;
using McpChannelSignalR.Hubs;
using McpChannelSignalR.McpTools;
using McpChannelSignalR.Modules;
using McpChannelSignalR.Services;
using McpChannelSignalR.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Shouldly;
using Tests.Integration.Fixtures;
using Tests.Unit.McpChannelSignalR;
using Tests.Unit.McpChannelSignalR.Fixtures;

namespace Tests.Integration.McpChannelSignalR;

// A topic is its owner's unless they share it, and an owner may grant someone every topic of the
// household. Asked as the household's people would ask it: over real connections carrying the
// headers the proxy copies on, to the hub as the server registers it, against the real topic store
// — because who a connection is, what the store pages past and what the hub refuses are three
// halves of one answer, and a call on a hub instance skips the first.
[Trait("Category", "Integration")]
public sealed partial class ChatHubTopicVisibilityTests(TopicSearchFixture redis)
    : IClassFixture<TopicSearchFixture>, IAsyncLifetime
{
    private const string Home = "home";
    private const string Fran = "fran";
    private const string Laura = "laura";

    // Granted "sees all conversations" by an owner.
    private const string Olga = "olga";

    // Every test its own agent, so the store the class shares never answers one test with another's.
    private readonly string _agent = $"agent-visibility-{Guid.NewGuid():N}";
    private readonly SessionService _sessions = new();
    private readonly ChannelInbox _inbox = new(new FakeTimeProvider());
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"attachments-{Guid.NewGuid():N}");
    private readonly List<HubConnection> _connections = [];
    private StreamService _streams = null!;
    private RedisThreadStateStore _store = null!;
    private RedisApprovalWaivers _waivers = null!;
    private WebApplication _app = null!;

    public async Task InitializeAsync()
    {
        _store = new RedisThreadStateStore(
            redis.Connection, new RetentionSettings { PurgeHorizon = TimeSpan.FromDays(365) }, TimeProvider.System);
        _waivers = new RedisApprovalWaivers(redis.Connection, new RetentionSettings());
        _streams = new StreamService(
            _sessions, _store, new Mock<IPushNotificationService>().Object, TimeProvider.System, NullLogger<StreamService>.Instance);
        var attachmentSettings = new AttachmentSettings { StoragePath = _root };
        var time = new FakeTimeProvider();
        var catalog = new Mock<IAgentCatalog>();
        catalog.Setup(c => c.GetAll()).Returns([new AgentCatalogEntry(_agent, "Agent", null)]);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services
            .AddChatSignalR()
            .AddSingleton(TimeProvider.System)
            .AddSingleton(_sessions)
            .AddSingleton(_streams)
            .AddSingleton<IHubNotificationSender, SignalRHubNotificationSender>()
            .AddSingleton<ApprovalService>()
            .AddSingleton<AlertService>()
            .AddSingleton(new ChannelNotificationEmitter(_inbox, DeliveryPolicy.Broadcast))
            .AddSingleton<ISessionAccounts>(new NamedAccounts())
            .AddSingleton<IHouseholdConfiguration>(new HouseholdSpacesAccounts
            {
                Saved = { [Home] = new SpacesSection { Spaces = [HouseholdSpace.Default, HouseholdSpace.Default with { Slug = "garden", Name = "Garden" }] } },
                SavedPeople =
                {
                    [Home] = new HouseholdMemberNames([
                        new HouseholdMemberName(Fran, "Fran"), new HouseholdMemberName(Laura, "Laura"),
                        new HouseholdMemberName(Olga, "Olga")
                    ])
                }
            })
            .AddSingleton(catalog.Object)
            .AddSingleton<IThreadStateStore>(_store)
            .AddSingleton<IApprovalWaivers>(_waivers)
            .AddSingleton<IConversationFactory>(new ConversationFactory(_store, TimeProvider.System))
            .AddSingleton(new Mock<IPushSubscriptionStore>().Object)
            .AddSingleton(new Mock<IPushNotificationService>().Object)
            .AddSingleton(new AttachmentService(
                attachmentSettings,
                new AttachmentTickets(attachmentSettings, time),
                new AttachmentStore(attachmentSettings, new RetentionSettings(), new FakeConversationLiveness(), time, NullLogger<AttachmentStore>.Instance),
                NullLogger<AttachmentService>.Instance))
            .AddSingleton(new RetentionSettings())
            .AddSingleton(new DictationSettings()).AddSingleton(new VoiceModeSettings()).AddSingleton(HubParts.Speech())
            .AddSingleton(TestAssertions.Verifier());

        _app = builder.Build();
        _app.MapHub<ChatHub>("/hubs/chat");
        await _app.StartAsync();
    }

    public async Task DisposeAsync()
    {
        foreach (var connection in _connections)
        {
            await connection.DisposeAsync();
        }

        // Stopped first: it ends its side of every connection while there are still services to do it with.
        await _app.StopAsync();
        await _app.DisposeAsync();
        _streams.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task ANewTopic_IsItsCreatorsAndNobodyElses()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);

        var topic = await StartTopicAsync(fran, "Fran's plum jam");

        (topic.OwnerId, topic.TenantId, topic.Shared, topic.OwnerName).ShouldBe((Fran, Home, false, "Fran"));
        (await ListAsync(fran)).ShouldContain(topic.TopicId);
        (await ListAsync(laura)).ShouldNotContain(topic.TopicId);
        (await SearchAsync(fran, "plum")).ShouldContain(topic.TopicId);
        (await SearchAsync(laura, "plum")).ShouldBeEmpty();
    }

    // A conversation begun on a picked model is saved with it: its first turn already ran on it.
    [Fact]
    public async Task ANewTopic_KeepsTheModelItWasBegunOn()
    {
        var fran = await ConnectAsync(Fran);
        var topicId = ConversationIdGenerator.NewTopicId();
        var identity = ConversationIdGenerator.CreateFor(topicId);
        var pick = new AgentConfigPatch { Model = "fran/pick" };

        await fran.InvokeAsync("SaveTopic",
            new TopicMetadata(topicId, identity.ChatId, identity.ThreadId, _agent, "Figs", DateTimeOffset.UtcNow, null,
                ConfigPatch: pick), true);

        (await _store.GetTopicAsync(Home, _agent, identity.ChatId, topicId))!.ConfigPatch.ShouldBe(pick);
    }

    // Naming the topic is not a way in: every call that reads it, writes it, continues it or joins
    // its stream refuses another person's private topic, and in the words it uses for one that
    // does not exist. One topic is asked every call in turn, a refused one leaving it as it was.
    [Fact]
    public async Task AnotherPersonsPrivateTopic_IsRefusedByName_WhateverIsCalled()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var topic = await StartTopicAsync(fran, "Fran's plum jam");

        foreach (var call in _callsByName)
        {
            var refusal = await Should.ThrowAsync<HubException>(() => Call(call, laura, topic), call);

            refusal.Message.ShouldContain("No such conversation", customMessage: call);
            var stored = (await _store.GetTopicAsync(Home, _agent, topic.ChatId, topic.TopicId)).ShouldNotBeNull(call);
            (stored.Name, stored.Shared, stored.ConfigPatch).ShouldBe(("Fran's plum jam", false, null), call);
            _sessions.TryGetSession(topic.TopicId, out _).ShouldBeTrue(call);
        }
    }

    private static readonly IReadOnlyList<string> _callsByName =
    [
        "GetHistory", "GetHistoryOutline", "GetSteps", "GetConversationUsage", "MarkTopicRead", "SaveTopic", "DeleteTopic", "SetTopicShared", "SetTopicArchived", "SetTopicConfig",
        "GetApprovalsWaived", "SetApprovalsWaived", "StartSideChat", "GetSideChats",
        "CancelTopic", "SendTurn", "SendMessage", "EnqueueMessage", "ResumeStream", "ResumeStreamFrom", "GetStreamState", "IsProcessing",
        "CreateUploadTicket", "GetPendingApprovalForTopic", "GetPendingApprovalsForTopic", "GetPendingQuestionsForTopic"
    ];

    private static Task Call(string call, HubConnection connection, TopicMetadata topic) => call switch
    {
        "GetHistory" => connection.InvokeAsync<IReadOnlyList<ChatHistoryMessage>>(
            "GetHistory", topic.AgentId, topic.ChatId, topic.ThreadId),
        "GetHistoryOutline" => connection.InvokeAsync<IReadOnlyList<ChatHistoryMessage>>(
            "GetHistoryOutline", topic.AgentId, topic.ChatId, topic.ThreadId),
        "GetSteps" => connection.InvokeAsync<IReadOnlyList<EntrySteps>>(
            "GetSteps", topic.AgentId, topic.ChatId, topic.ThreadId, new[] { "entry-1" }),
        "GetConversationUsage" => connection.InvokeAsync<ConversationUsage?>(
            "GetConversationUsage", topic.AgentId, topic.ChatId, topic.ThreadId),
        "MarkTopicRead" => connection.InvokeAsync("MarkTopicRead", topic.AgentId, topic.ChatId, topic.TopicId),
        "SaveTopic" => connection.InvokeAsync("SaveTopic", topic with { Name = "Laura's now" }, false),
        "DeleteTopic" => connection.InvokeAsync("DeleteTopic", topic.AgentId, topic.TopicId, topic.ChatId, topic.ThreadId),
        "SetTopicShared" => connection.InvokeAsync("SetTopicShared", topic.AgentId, topic.ChatId, topic.TopicId, true),
        "SetTopicArchived" => connection.InvokeAsync("SetTopicArchived", topic.AgentId, topic.ChatId, topic.TopicId, true),
        "SetTopicConfig" => connection.InvokeAsync("SetTopicConfig", topic.AgentId, topic.ChatId, topic.TopicId,
            new AgentConfigPatch { Model = "laura/pick" }),
        "GetApprovalsWaived" => connection.InvokeAsync<bool>(
            "GetApprovalsWaived", topic.AgentId, topic.ChatId, topic.TopicId),
        "SetApprovalsWaived" => connection.InvokeAsync(
            "SetApprovalsWaived", topic.AgentId, topic.ChatId, topic.TopicId, true),
        "StartSideChat" => connection.InvokeAsync<StartedSideChat>(
            "StartSideChat", topic.AgentId, topic.TopicId, topic.ChatId, ConversationIdGenerator.NewTopicId(), "Aside", null),
        "GetSideChats" => connection.InvokeAsync<TopicPage>("GetSideChats", topic.AgentId, topic.TopicId, topic.ChatId),
        "CancelTopic" => connection.InvokeAsync("CancelTopic", topic.TopicId),
        "SendTurn" => TakenAsync(connection.StreamAsync<SendReceipt>("SendTurn", new TurnRequest(topic.TopicId, "c-1", "let me in"))),
        "SendMessage" => ReadAllAsync(connection.StreamAsync<ChatStreamMessage>(
            "SendMessage", topic.TopicId, "let me in", null, null, null)),
        "EnqueueMessage" => connection.InvokeAsync<bool>("EnqueueMessage", topic.TopicId, "let me in", null, null, null),
        "ResumeStream" => ReadAllAsync(connection.StreamAsync<ChatStreamMessage>("ResumeStream", topic.TopicId)),
        "ResumeStreamFrom" => ReadAllAsync(connection.StreamAsync<ChatStreamMessage>(
            "ResumeStreamFrom", topic.TopicId, new StreamSeen(0, []))),
        "GetStreamState" => connection.InvokeAsync<StreamState?>("GetStreamState", topic.TopicId),
        "IsProcessing" => connection.InvokeAsync<bool>("IsProcessing", topic.TopicId),
        "CreateUploadTicket" => connection.InvokeAsync<UploadTicket>("CreateUploadTicket", topic.TopicId),
        "GetPendingApprovalForTopic" => connection.InvokeAsync<ToolApprovalRequestMessage?>(
            "GetPendingApprovalForTopic", topic.TopicId),
        "GetPendingApprovalsForTopic" => connection.InvokeAsync<IReadOnlyList<ToolApprovalRequestMessage>>(
            "GetPendingApprovalsForTopic", topic.TopicId),
        "GetPendingQuestionsForTopic" => connection.InvokeAsync<IReadOnlyList<QuestionAskedMessage>>(
            "GetPendingQuestionsForTopic", topic.TopicId),
        _ => throw new ArgumentOutOfRangeException(nameof(call), call, null)
    };

    // A refused send is its answer, where every other call throws.
    private static async Task TakenAsync(IAsyncEnumerable<SendReceipt> sent)
    {
        if ((await sent.SingleAsync()).Refusal is { } refusal)
        {
            throw new HubException(refusal);
        }
    }

    // Opening a conversation for sending is answered no rather than refused, the way a session the
    // server will not start always was.
    [Fact]
    public async Task AnotherPersonsPrivateTopic_CannotBeOpenedForSending()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var topic = await StartTopicAsync(fran, "Fran's plum jam");

        (await laura.InvokeAsync<bool>("StartSession", topic.AgentId, topic.TopicId, topic.ChatId, topic.ThreadId, "x"))
            .ShouldBeFalse();
    }

    // What a conversation has cost and what it reads as now is for whoever may read it: its owner, and
    // the household once it is shared. One nothing was asked of yet has none.
    [Fact]
    public async Task AConversationsUsage_IsReadByWhoeverSeesIt()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var topic = await StartTopicAsync(fran, "Fran's plum jam");
        var usage = () => fran.InvokeAsync<ConversationUsage?>("GetConversationUsage", topic.AgentId, topic.ChatId, topic.ThreadId);
        (await usage()).ShouldBeNull();

        await _store.CountAsync(
            new AgentKey(new ConversationIdentity(topic.ChatId, topic.ThreadId).ConversationId, _agent).ToString(),
            new RequestUsage(1_200, 80, 900, new ContextSize(1_280, 500_000, 1_000_000)), default);

        var counted = new ConversationUsage(1_200, 80, 900, 1, 1_280, 500_000, 1_000_000);
        (await usage()).ShouldBe(counted);
        await fran.InvokeAsync("SetTopicShared", topic.AgentId, topic.ChatId, topic.TopicId, true);
        (await laura.InvokeAsync<ConversationUsage?>("GetConversationUsage", topic.AgentId, topic.ChatId, topic.ThreadId))
            .ShouldBe(counted);
    }

    // A waiver is its giver's alone, in a conversation the household shares too, and each of their pages is told,
    // whichever space it is in. The agent reads it by the conversation's id.
    [Fact]
    public async Task WaivingAConversationsApprovals_IsEachPersonsOwn_AndToldToTheirPagesAlone()
    {
        var fran = await ConnectAsync(Fran);
        var elsewhere = await ConnectInSpaceAsync(Fran, "garden");
        var laura = await ConnectAsync(Laura);
        var topic = await StartTopicAsync(fran, "Fran's plum jam");
        await fran.InvokeAsync("SetTopicShared", topic.AgentId, topic.ChatId, topic.TopicId, true);
        var told = new ConcurrentQueue<(string Page, ApprovalsWaivedNotification Said)>();
        foreach (var (page, connection) in new[] { ("fran", fran), ("elsewhere", elsewhere), ("laura", laura) })
        {
            connection.On<ApprovalsWaivedNotification>("OnApprovalsWaived", said => told.Enqueue((page, said)));
        }

        Task set(HubConnection by, bool waived) =>
            by.InvokeAsync("SetApprovalsWaived", topic.AgentId, topic.ChatId, topic.TopicId, waived);
        Task<bool> read(HubConnection by) =>
            by.InvokeAsync<bool>("GetApprovalsWaived", topic.AgentId, topic.ChatId, topic.TopicId);

        await set(fran, waived: true);

        (await read(fran), await read(laura)).ShouldBe((true, false));
        await Eventually.Until(() => told.Count == 2, "Fran's pages to be told");
        await Eventually.Settle();
        told.ShouldBe(
            [("fran", new ApprovalsWaivedNotification(topic.TopicId, true)), ("elsewhere", new ApprovalsWaivedNotification(topic.TopicId, true))],
            ignoreOrder: true);
        var conversation = new ConversationIdentity(topic.ChatId, topic.ThreadId).ConversationId;
        (await _waivers.IsWaivedAsync(conversation, new Account(Home, Fran), default)).ShouldBeTrue();

        await set(laura, waived: true);
        await set(fran, waived: false);

        (await read(fran), await read(laura)).ShouldBe((false, true));
    }

    // A conversation no topic of this chat holds — another channel's, say — is nobody's to read by
    // naming it, and is not adopted by saving a topic over it.
    [Fact]
    public async Task AConversationNoTopicHolds_IsNeitherReadNorTakenOver()
    {
        var laura = await ConnectAsync(Laura);
        await _store.AppendMessagesAsync(
            new AgentKey("123:0", _agent).ToString(),
            [new ChatMessage(ChatRole.User, "a Telegram secret")]);
        await _store.CountAsync(new AgentKey("123:0", _agent).ToString(), new RequestUsage(900, 40, 0, new ContextSize(940, null, null)), default);
        var takeover = new TopicMetadata("t-takeover", 123, 0, _agent, "mine now", DateTimeOffset.UtcNow, null);

        (await laura.InvokeAsync<IReadOnlyList<ChatHistoryMessage>>("GetHistory", _agent, 123L, 0L)).ShouldBeEmpty();
        (await laura.InvokeAsync<IReadOnlyList<ChatHistoryMessage>>("GetHistoryOutline", _agent, 123L, 0L)).ShouldBeEmpty();
        (await laura.InvokeAsync<IReadOnlyList<EntrySteps>>("GetSteps", _agent, 123L, 0L, new[] { "entry-1" })).ShouldBeEmpty();
        (await laura.InvokeAsync<ConversationUsage?>("GetConversationUsage", _agent, 123L, 0L)).ShouldBeNull();
        await Should.ThrowAsync<HubException>(() => laura.InvokeAsync("SaveTopic", takeover, true));
        (await laura.InvokeAsync<bool>("StartSession", _agent, "t-takeover", 123L, 0L, "x")).ShouldBeFalse();
        (await _store.GetTopicByChatIdAndThreadIdAsync(_agent, 123, 0)).ShouldBeNull();
    }

    // Deleting one's own topic deletes its conversation and no other: a thread the topic does not
    // hold is not named into the delete beside it.
    [Fact]
    public async Task DeletingATopic_UnderAnotherThread_DeletesNothing()
    {
        var fran = await ConnectAsync(Fran);
        var topic = await StartTopicAsync(fran, "Fran's plum jam");
        var elsewhere = new AgentKey(new ConversationIdentity(topic.ChatId, topic.ThreadId + 1).ConversationId, _agent).ToString();
        await _store.AppendMessagesAsync(elsewhere, [new ChatMessage(ChatRole.User, "someone else's")]);

        await Should.ThrowAsync<HubException>(() =>
            fran.InvokeAsync("DeleteTopic", topic.AgentId, topic.TopicId, topic.ChatId, topic.ThreadId + 1));

        (await _store.GetMessagesAsync(elsewhere)).ShouldNotBeNull();
        (await _store.GetTopicAsync(Home, _agent, topic.ChatId, topic.TopicId)).ShouldNotBeNull();
    }

    [Fact]
    public async Task ASharedTopic_IsTheHouseholdsToReadAndContinue_EachMessageItsSendersOwnTurn()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var topic = await StartTopicAsync(fran, "Fran's plum jam");

        await fran.InvokeAsync("SetTopicShared", topic.AgentId, topic.ChatId, topic.TopicId, true);

        (await ListAsync(laura)).ShouldContain(topic.TopicId);
        (await SearchAsync(laura, "plum")).ShouldContain(topic.TopicId);
        await laura.InvokeAsync<IReadOnlyList<ChatHistoryMessage>>("GetHistory", topic.AgentId, topic.ChatId, topic.ThreadId);
        (await laura.InvokeAsync<bool>("StartSession", topic.AgentId, topic.TopicId, topic.ChatId, topic.ThreadId, topic.Name))
            .ShouldBeTrue();
        await ReceiveAsync();
        _ = laura.StreamAsync<ChatStreamMessage>("SendMessage", topic.TopicId, "and some figs", null, null, null)
            .GetAsyncEnumerator().MoveNextAsync().AsTask();

        var turn = await SingleTurnAsync();
        turn.Principal.ShouldBe(new Principal("signalr", Laura, new Account(Home, Laura)));
        turn.Sender.ShouldBe("Laura");
    }

    // Continuing a shared topic is anyone's who sees it; what it is called, whether it exists and whether
    // it is archived, for everyone who lists it, stay its owner's to say.
    [Fact]
    public async Task ASharedTopic_IsRenamedArchivedOrDeletedByItsOwnerAlone()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var topic = await StartTopicAsync(fran, "Fran's plum jam");
        await fran.InvokeAsync("SetTopicShared", topic.AgentId, topic.ChatId, topic.TopicId, true);

        foreach (var call in new[] { "SaveTopic", "SetTopicArchived", "DeleteTopic" })
        {
            var refusal = await Should.ThrowAsync<HubException>(() => Call(call, laura, topic), call);

            refusal.Message.ShouldContain("Only the person whose conversation this is", customMessage: call);
            var stored = (await _store.GetTopicAsync(Home, _agent, topic.ChatId, topic.TopicId)).ShouldNotBeNull(call);
            stored.Name.ShouldBe("Fran's plum jam", call);
            stored.ArchivedByHand.ShouldBeFalse(call);
        }
    }

    // The model a conversation runs on is part of continuing it, so it is whoever continues it's to pick.
    [Fact]
    public async Task ASharedTopic_ItsModelIsPickedByWhoeverContinuesIt()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var topic = await StartTopicAsync(fran, "Fran's plum jam");
        await fran.InvokeAsync("SetTopicShared", topic.AgentId, topic.ChatId, topic.TopicId, true);
        var pick = new AgentConfigPatch { Model = "laura/pick", ReasoningEffort = "low" };

        await laura.InvokeAsync("SetTopicConfig", topic.AgentId, topic.ChatId, topic.TopicId, pick);

        (await _store.GetTopicAsync(Home, _agent, topic.ChatId, topic.TopicId))!.ConfigPatch.ShouldBe(pick);
    }

    [Fact]
    public async Task ASharedTopic_IsStoppedAndAttachedToByWhoeverContinuesIt()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var topic = await StartTopicAsync(fran, "Fran's plum jam");
        await fran.InvokeAsync("SetTopicShared", topic.AgentId, topic.ChatId, topic.TopicId, true);
        (await laura.InvokeAsync<bool>("StartSession", topic.AgentId, topic.TopicId, topic.ChatId, topic.ThreadId, topic.Name))
            .ShouldBeTrue();

        (await laura.InvokeAsync<UploadTicket>("CreateUploadTicket", topic.TopicId)).ShouldNotBeNull();
        await laura.InvokeAsync("MarkTopicRead", topic.AgentId, topic.ChatId, topic.TopicId);
        await laura.InvokeAsync("CancelTopic", topic.TopicId);
    }

    // A topic nobody owns has nobody to defer to: whoever sees it names it, as before topics had owners.
    [Fact]
    public async Task ATopicNobodyOwns_IsRenamedByWhoeverSeesIt()
    {
        var laura = await ConnectAsync(Laura);
        await ShowGroupsCopyAsync("33:43");
        var topic = (await _store.GetTopicByChatIdAndThreadIdAsync(_agent, 33, 43)).ShouldNotBeNull();

        await laura.InvokeAsync("SaveTopic", topic with { Name = "The kitchen's paella" }, false);

        (await _store.GetTopicAsync(Home, _agent, 33, topic.TopicId))!.Name.ShouldBe("The kitchen's paella");
    }

    // A file is downloaded only by somebody who sees the topic it was kept in, found under the agent
    // the file names: a household's own agent may go by an id the home's registered agents lack, and
    // asking only those found no topic, which let anyone holding the file's id mint its download.
    [Fact]
    public async Task AFileInAnotherPersonsPrivateTopic_UnderAnAgentTheHomeLacks_IsNotDownloaded()
    {
        var laura = await ConnectAsync(Laura);
        var ownAgent = $"{_agent}-own";
        var topicId = ConversationIdGenerator.NewTopicId();
        var identity = ConversationIdGenerator.CreateFor(topicId);
        await _store.SaveTopicAsync(new TopicMetadata(
            topicId, identity.ChatId, identity.ThreadId, ownAgent, "Fran's scan", DateTimeOffset.UtcNow, null,
            TenantId: Home, OwnerId: Fran));
        var file = await KeepFileAsync(new AgentKey(identity.ConversationId, ownAgent));

        (await Should.ThrowAsync<HubException>(() => laura.InvokeAsync<AttachmentDownload?>(
            "CreateAttachmentDownload", file.Id))).Message.ShouldContain("No such conversation");
    }

    private async Task<AttachmentReference> KeepFileAsync(AgentKey conversation)
    {
        var store = new AttachmentStore(new AttachmentSettings { StoragePath = _root }, new RetentionSettings(),
            new FakeConversationLiveness(), TimeProvider.System, NullLogger<AttachmentStore>.Instance);
        using var content = new MemoryStream("scan"u8.ToArray());
        return await store.SaveAsync(conversation, "default", "scan.png", "image/png", content, CancellationToken.None);
    }

    // A topic nobody owns is still the household's it was recorded for — a Telegram group's copy names
    // the household the group is bound to — and no other household's.
    [Fact]
    public async Task ATopicNobodyOwns_OfAnotherHousehold_IsNotSeen()
    {
        var laura = await ConnectAsync(Laura);
        var topicId = ConversationIdGenerator.NewTopicId();
        var identity = ConversationIdGenerator.CreateFor(topicId);
        await _store.SaveTopicAsync(new TopicMetadata(
            topicId, identity.ChatId, identity.ThreadId, _agent, "The neighbours' group", DateTimeOffset.UtcNow, null,
            TenantId: "away", Shared: true));

        (await ListAsync(laura)).ShouldNotContain(topicId);
        (await SearchAsync(laura, "neighbours")).ShouldNotContain(topicId);
        (await Should.ThrowAsync<HubException>(() => laura.InvokeAsync<IReadOnlyList<ChatHistoryMessage>>(
            "GetHistory", _agent, identity.ChatId, identity.ThreadId))).Message.ShouldContain("No such conversation");
    }

    [Fact]
    public async Task UnsharingATopic_HidesItFromTheHouseholdAgain()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var topic = await StartTopicAsync(fran, "Fran's plum jam");
        await fran.InvokeAsync("SetTopicShared", topic.AgentId, topic.ChatId, topic.TopicId, true);

        await fran.InvokeAsync("SetTopicShared", topic.AgentId, topic.ChatId, topic.TopicId, false);

        (await ListAsync(laura)).ShouldNotContain(topic.TopicId);
        await Should.ThrowAsync<HubException>(() => laura.InvokeAsync<IReadOnlyList<ChatHistoryMessage>>(
            "GetHistory", topic.AgentId, topic.ChatId, topic.ThreadId));
    }

    // Reading a topic is not deciding who else reads it: a member continuing a shared topic and
    // someone who sees every topic are refused the flag alike.
    [Fact]
    public async Task OnlyItsOwner_SharesOrUnsharesATopic()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var olga = await ConnectAsync(Olga, "sees-all");
        var shared = await StartTopicAsync(fran, "Fran's plum jam");
        var mine = await StartTopicAsync(fran, "Fran's quince paste");
        await fran.InvokeAsync("SetTopicShared", shared.AgentId, shared.ChatId, shared.TopicId, true);

        await Should.ThrowAsync<HubException>(
            () => laura.InvokeAsync("SetTopicShared", shared.AgentId, shared.ChatId, shared.TopicId, false));
        await Should.ThrowAsync<HubException>(
            () => olga.InvokeAsync("SetTopicShared", mine.AgentId, mine.ChatId, mine.TopicId, true));

        (await _store.GetTopicAsync(Home, _agent, shared.ChatId, shared.TopicId))!.Shared.ShouldBeTrue();
        (await _store.GetTopicAsync(Home, _agent, mine.ChatId, mine.TopicId))!.Shared.ShouldBeFalse();
    }

    [Fact]
    public async Task SomeoneWhoSeesAll_SeesEveryTopicOfTheHousehold()
    {
        var fran = await ConnectAsync(Fran);
        var olga = await ConnectAsync(Olga, "sees-all");
        var topic = await StartTopicAsync(fran, "Fran's plum jam");

        (await ListAsync(olga)).ShouldContain(topic.TopicId);
        (await SearchAsync(olga, "plum")).ShouldContain(topic.TopicId);
        await olga.InvokeAsync<IReadOnlyList<ChatHistoryMessage>>("GetHistory", topic.AgentId, topic.ChatId, topic.ThreadId);
    }

    // Seeing every topic is reading them: another person's private topic is theirs alone to
    // continue, rename, delete or stop, and to mark read.
    [Fact]
    public async Task SomeoneWhoSeesAll_CannotChangeAnotherPersonsPrivateTopic_WhateverIsCalled()
    {
        var fran = await ConnectAsync(Fran);
        var olga = await ConnectAsync(Olga, "sees-all");
        var topic = await StartTopicAsync(fran, "Fran's plum jam");
        (await olga.InvokeAsync<bool>("StartSession", topic.AgentId, topic.TopicId, topic.ChatId, topic.ThreadId, topic.Name))
            .ShouldBeTrue();

        foreach (var call in _changesByName)
        {
            await Should.ThrowAsync<HubException>(() => Call(call, olga, topic), call);

            var stored = (await _store.GetTopicAsync(Home, _agent, topic.ChatId, topic.TopicId)).ShouldNotBeNull(call);
            (stored.Name, stored.ConfigPatch).ShouldBe(("Fran's plum jam", null), call);
            (await ReceiveAsync()).ShouldBeEmpty(call);
        }
    }

    private static readonly IReadOnlyList<string> _changesByName =
    [
        "SaveTopic", "DeleteTopic", "SetTopicShared", "SetTopicArchived", "SetTopicConfig",
        "SetApprovalsWaived", "CancelTopic", "SendTurn", "SendMessage", "EnqueueMessage", "CreateUploadTicket"
    ];

    // How far a topic was read is each person's: someone who sees all reads another person's private
    // topic for themselves — their badge clears, its owner's stays. Before, their read was never kept
    // and the badge on every other person's topic stayed for good.
    [Fact]
    public async Task SomeoneWhoSeesAll_ReadingAnotherPersonsTopic_ReadsItForThemselvesAlone()
    {
        var fran = await ConnectAsync(Fran);
        var olga = await ConnectAsync(Olga, "sees-all");
        var topic = await StartTopicAsync(fran, "Fran's plum jam");
        await _store.AppendMessagesAsync(
            new AgentKey(new ConversationIdentity(topic.ChatId, topic.ThreadId).ConversationId, _agent).ToString(),
            [new ChatMessage(ChatRole.Assistant, "plums need pectin")]);

        await olga.InvokeAsync("MarkTopicRead", topic.AgentId, topic.ChatId, topic.TopicId);

        var olgas = (await olga.InvokeAsync<TopicPage>("GetTopicPage", _agent, "default", null, 50, false))
            .Topics.Single(t => t.TopicId == topic.TopicId);
        (olgas.MessageCount - olgas.ReadPosition).ShouldBe(0);
        var frans = (await fran.InvokeAsync<TopicPage>("GetTopicPage", _agent, "default", null, 50, false))
            .Topics.Single(t => t.TopicId == topic.TopicId);
        (frans.MessageCount - frans.ReadPosition).ShouldBe(1);
    }

    // Reading is never deciding: the prompt is shown to whoever sees the topic, and only the person
    // whose topic it is settles it.
    [Fact]
    public async Task SomeoneWhoSeesAll_SeesAnotherPersonsApprovalButCannotAnswerIt()
    {
        var fran = await ConnectAsync(Fran);
        var olga = await ConnectAsync(Olga, "sees-all");
        var topic = await StartTopicAsync(fran, "Fran's plum jam");
        var asked = _app.Services.GetRequiredService<ApprovalService>().RequestApprovalAsync(new RequestApprovalParams
        {
            ConversationId = new ConversationIdentity(topic.ChatId, topic.ThreadId).ConversationId,
            Requests = [new ToolApprovalRequest("msg-1", "mcp__shop__buy", new Dictionary<string, object?>())]
        });

        var shown = (await olga.InvokeAsync<ToolApprovalRequestMessage?>("GetPendingApprovalForTopic", topic.TopicId))
            .ShouldNotBeNull();
        (await olga.InvokeAsync<bool>("RespondToApprovalAsync", shown.ApprovalId, ToolApprovalResult.Approved))
            .ShouldBeFalse();
        await Eventually.Settle();
        asked.IsCompleted.ShouldBeFalse();
        (await fran.InvokeAsync<bool>("IsApprovalPending", shown.ApprovalId)).ShouldBeTrue();

        (await fran.InvokeAsync<bool>("RespondToApprovalAsync", shown.ApprovalId, ToolApprovalResult.Rejected))
            .ShouldBeTrue();
        (await asked.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe("rejected");
    }

    // An approval is its asker's: in a topic the whole household sees — a group's, which nobody owns
    // and anybody seeing it could answer for as long as nothing recorded the asker — the
    // member reading along and the one who sees everything are told no, and only the person whose
    // turn asked settles it.
    [Fact]
    public async Task AnApprovalIsItsAskers_EveryoneElsesAnswerIsIgnored()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var olga = await ConnectAsync(Olga, "sees-all");
        await ShowGroupsCopyAsync("33:43");
        var topic = (await _store.GetTopicByChatIdAndThreadIdAsync(_agent, 33, 43)).ShouldNotBeNull();
        topic.OwnerId.ShouldBeNull();
        var asked = Approvals.RequestApprovalAsync(
            new RequestApprovalParams
            {
                ConversationId = new ConversationIdentity(topic.ChatId, topic.ThreadId).ConversationId,
                Requests = _buy
            },
            new Account(Home, Fran));

        var shown = (await laura.InvokeAsync<ToolApprovalRequestMessage?>("GetPendingApprovalForTopic", topic.TopicId))
            .ShouldNotBeNull();
        shown.AskedBy.ShouldBe(Fran);
        (await laura.InvokeAsync<bool>("RespondToApprovalAsync", shown.ApprovalId, ToolApprovalResult.Approved))
            .ShouldBeFalse();
        (await olga.InvokeAsync<bool>("RespondToApprovalAsync", shown.ApprovalId, ToolApprovalResult.Approved))
            .ShouldBeFalse();
        await Eventually.Settle();
        asked.IsCompleted.ShouldBeFalse();

        (await fran.InvokeAsync<bool>("RespondToApprovalAsync", shown.ApprovalId, ToolApprovalResult.Approved))
            .ShouldBeTrue();
        (await asked.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe("approved");
    }

    // The model's own question is its asker's as an approval is: whoever reads along sees the card and
    // answers nothing, and the asker's answer takes it off every page showing it.
    [Fact]
    public async Task AQuestionIsItsAskers_EveryoneElsesAnswerIsIgnored()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var olga = await ConnectAsync(Olga, "sees-all");
        await ShowGroupsCopyAsync("33:43");
        var topic = (await _store.GetTopicByChatIdAndThreadIdAsync(_agent, 33, 43)).ShouldNotBeNull();
        var resolved = new TaskCompletionSource<QuestionResolvedNotification>(TaskCreationOptions.RunContinuationsAsynchronously);
        laura.On<QuestionResolvedNotification>("OnQuestionResolved", resolved.SetResult);
        var asked = Approvals.AskQuestionAsync(
            new AskQuestionParams
            {
                QuestionId = Guid.NewGuid().ToString("N"),
                ConversationId = new ConversationIdentity(topic.ChatId, topic.ThreadId).ConversationId,
                Question = "Which jam?",
                Choices = ["Plum", "Fig"]
            },
            new Account(Home, Fran));

        var shown = (await laura.InvokeAsync<IReadOnlyList<QuestionAskedMessage>>("GetPendingQuestionsForTopic", topic.TopicId))
            .ShouldHaveSingleItem();
        shown.AskedBy.ShouldBe(Fran);
        shown.Choices.ShouldBe(["Plum", "Fig"]);
        (await laura.InvokeAsync<bool>("AnswerQuestion", shown.QuestionId, "Fig")).ShouldBeFalse();
        (await olga.InvokeAsync<bool>("AnswerQuestion", shown.QuestionId, "Fig")).ShouldBeFalse();
        (await fran.InvokeAsync<bool>("AnswerQuestion", shown.QuestionId, "   ")).ShouldBeFalse();
        await Eventually.Settle();
        asked.IsCompleted.ShouldBeFalse();

        (await fran.InvokeAsync<bool>("AnswerQuestion", shown.QuestionId, " Plum ")).ShouldBeTrue();

        (await asked.WaitAsync(TimeSpan.FromSeconds(10))).Answer.ShouldBe("Plum");
        (await resolved.Task.WaitAsync(TimeSpan.FromSeconds(10))).QuestionId.ShouldBe(shown.QuestionId);
        (await fran.InvokeAsync<bool>("AnswerQuestion", shown.QuestionId, "Fig")).ShouldBeFalse();
    }

    // A topic waiting on a question is marked on its row for whoever may see it, on whichever page they
    // are: told as it is asked, and read back by a page that connects later. Nobody else hears of it.
    [Fact]
    public async Task AWaitingQuestion_IsToldToWhoeverMaySeeItsTopic_AndReadBackByAPageThatConnectsLater()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var topic = await StartTopicAsync(fran, "Fran's quince jam");
        var told = new TaskCompletionSource<QuestionWaitingNotification>(TaskCreationOptions.RunContinuationsAsynchronously);
        var toldLaura = false;
        fran.On<QuestionWaitingNotification>("OnQuestionAsked", told.SetResult);
        laura.On<QuestionWaitingNotification>("OnQuestionAsked", _ => toldLaura = true);
        var questionId = Guid.NewGuid().ToString("N");

        var asked = Approvals.AskQuestionAsync(
            new AskQuestionParams
            {
                QuestionId = questionId,
                ConversationId = new ConversationIdentity(topic.ChatId, topic.ThreadId).ConversationId,
                Question = "Which jam?"
            },
            new Account(Home, Fran));

        var heard = await told.Task.WaitAsync(TimeSpan.FromSeconds(10));
        (heard.TopicId, heard.Asked.QuestionId).ShouldBe((topic.TopicId, questionId));
        var franLater = await ConnectAsync(Fran);
        var franElsewhere = await ConnectInSpaceAsync(Fran, "garden");
        (await franLater.InvokeAsync<IReadOnlyList<QuestionWaitingNotification>>("GetWaitingQuestions"))
            .ShouldHaveSingleItem().Asked.QuestionId.ShouldBe(questionId);
        (await laura.InvokeAsync<IReadOnlyList<QuestionWaitingNotification>>("GetWaitingQuestions")).ShouldBeEmpty();
        (await franElsewhere.InvokeAsync<IReadOnlyList<QuestionWaitingNotification>>("GetWaitingQuestions")).ShouldBeEmpty();
        toldLaura.ShouldBeFalse();

        (await fran.InvokeAsync<bool>("AnswerQuestion", questionId, "Quince")).ShouldBeTrue();
        await asked.WaitAsync(TimeSpan.FromSeconds(10));
        (await franLater.InvokeAsync<IReadOnlyList<QuestionWaitingNotification>>("GetWaitingQuestions")).ShouldBeEmpty();
    }

    // Naming a question asked in a topic the caller cannot see is refused like the topic itself.
    [Fact]
    public async Task AQuestionInATopicTheCallerCannotSee_IsNoSuchConversation()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var topic = await StartTopicAsync(fran, "Fran's plum jam");
        var questionId = Guid.NewGuid().ToString("N");
        var asked = Approvals.AskQuestionAsync(new AskQuestionParams
        {
            QuestionId = questionId,
            ConversationId = new ConversationIdentity(topic.ChatId, topic.ThreadId).ConversationId,
            Question = "Which jam?"
        });

        var refusal = await Should.ThrowAsync<HubException>(() => laura.InvokeAsync<bool>("AnswerQuestion", questionId, "Fig"));

        refusal.Message.ShouldContain("No such conversation");
        asked.IsCompleted.ShouldBeFalse();
        (await fran.InvokeAsync<bool>("AnswerQuestion", questionId, "Plum")).ShouldBeTrue();
        (await asked.WaitAsync(TimeSpan.FromSeconds(10))).Answer.ShouldBe("Plum");
    }

    // Unlike an approval, a question waits with no topic to say whose it is; acting for nobody too, it
    // is then nobody's to answer, whoever learns its id.
    [Fact]
    public async Task AQuestionActingForNobody_WithNoTopicYet_IsAnsweredByNobody()
    {
        var laura = await ConnectAsync(Laura);
        var questionId = Guid.NewGuid().ToString("N");
        var asked = Approvals.AskQuestionAsync(new AskQuestionParams
        {
            QuestionId = questionId, ConversationId = "9041:9042", Question = "Which jam?"
        });

        (await laura.InvokeAsync<bool>("AnswerQuestion", questionId, "Fig")).ShouldBeFalse();

        asked.IsCompleted.ShouldBeFalse();
    }

    // A question nabu asked aloud is offered to its asker on every chat client they hold, whichever
    // space each is in — and to nobody else, not even whoever sees every topic.
    [Fact]
    public async Task AnApprovalOfferedToItsAsker_ReachesEveryConnectionOfTheirsAndNobodyElses()
    {
        var fran = await ConnectAsync(Fran);
        var franElsewhere = await ConnectInSpaceAsync(Fran, "garden");
        var laura = await ConnectAsync(Laura);
        var olga = await ConnectAsync(Olga, "sees-all");
        var offers = ListenForOffers(("fran", fran), ("fran-elsewhere", franElsewhere), ("laura", laura), ("olga", olga));
        var approvalId = Guid.NewGuid().ToString("N");

        var offered = Approvals.OfferApprovalAsync(new OfferApprovalParams
        {
            ApprovalId = approvalId, ConversationId = "31:41", Asker = new Account(Home, Fran), Requests = _buy
        });

        await Eventually.Until(() => offers.Count == 2, "both of Fran's connections to be offered it");
        await Eventually.Settle();
        offers.Who(approvalId).ShouldBe(["fran", "fran-elsewhere"], ignoreOrder: true);
        (await franElsewhere.InvokeAsync<IReadOnlyList<ToolApprovalRequestMessage>>("GetOfferedApprovals"))
            .ShouldHaveSingleItem().ApprovalId.ShouldBe(approvalId);
        (await laura.InvokeAsync<IReadOnlyList<ToolApprovalRequestMessage>>("GetOfferedApprovals")).ShouldBeEmpty();
        (await laura.InvokeAsync<bool>("RespondToApprovalAsync", approvalId, ToolApprovalResult.Approved))
            .ShouldBeFalse();

        (await franElsewhere.InvokeAsync<bool>("RespondToApprovalAsync", approvalId, ToolApprovalResult.Approved))
            .ShouldBeTrue();
        (await offered.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe("approved");
    }

    // A timer with no satellite rings on every chat client its person holds, whichever space each is
    // in, and on nobody else's; dismissed on one of them, it stops on all of them.
    [Fact]
    public async Task AnAlertRingingForItsOwner_ReachesEveryConnectionOfTheirs_AndADismissalOnOneStopsItOnAll()
    {
        var fran = await ConnectAsync(Fran);
        var franElsewhere = await ConnectInSpaceAsync(Fran, "garden");
        var laura = await ConnectAsync(Laura);
        var olga = await ConnectAsync(Olga, "sees-all");
        var rung = new Offers();
        var stopped = new Offers();
        foreach (var (who, connection) in new[] { ("fran", fran), ("fran-elsewhere", franElsewhere), ("laura", laura), ("olga", olga) })
        {
            connection.On<AlertOfferedNotification>("OnAlertOffered", n => rung.Add(who, n.AlertId));
            connection.On<AlertSettledNotification>("OnAlertSettled", n => stopped.Add(who, n.AlertId));
        }

        var alertId = Guid.NewGuid().ToString("N");

        var ringing = Alerts.OfferAlertAsync(new OfferAlertParams
        {
            AlertId = alertId,
            Owner = new Account(Home, Fran),
            Text = "pasta is ready",
            RingsFor = TimeSpan.FromMinutes(2)
        }, CancellationToken.None);

        await Eventually.Until(() => rung.Count == 2, "both of Fran's connections to ring");
        await Eventually.Settle();
        rung.Who(alertId).ShouldBe(["fran", "fran-elsewhere"], ignoreOrder: true);
        (await franElsewhere.InvokeAsync<IReadOnlyList<AlertOfferedNotification>>("GetOfferedAlerts"))
            .ShouldHaveSingleItem().Text.ShouldBe("pasta is ready");
        (await laura.InvokeAsync<IReadOnlyList<AlertOfferedNotification>>("GetOfferedAlerts")).ShouldBeEmpty();
        (await olga.InvokeAsync<bool>("DismissAlert", alertId)).ShouldBeFalse();

        (await franElsewhere.InvokeAsync<bool>("DismissAlert", alertId)).ShouldBeTrue();

        (await ringing.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(ChannelProtocol.AlertDismissed);
        await Eventually.Until(() => stopped.Count == 2, "both of Fran's connections to stop ringing");
        stopped.Who(alertId).ShouldBe(["fran", "fran-elsewhere"], ignoreOrder: true);
        (await fran.InvokeAsync<bool>("DismissAlert", alertId)).ShouldBeFalse();
    }

    // A private topic's news reaches its owner and whoever sees every topic, and nobody else in the
    // space: not even the fact that it went.
    [Fact]
    public async Task APrivateTopicsChanges_ReachItsOwnerAndWhoeverSeesAll_AndNobodyElse()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var olga = await ConnectAsync(Olga, "sees-all");
        var heard = Listen(("fran", fran), ("laura", laura), ("olga", olga));
        var topic = await StartTopicAsync(fran, "Fran's plum jam");

        await fran.InvokeAsync("DeleteTopic", topic.AgentId, topic.TopicId, topic.ChatId, topic.ThreadId);

        await Eventually.Until(() => heard.About(topic.TopicId).Count == 2, "the owner and whoever sees all to hear");
        await Eventually.Settle();
        heard.About(topic.TopicId).Select(h => h.Who).ShouldBe(["fran", "olga"], ignoreOrder: true);
    }

    // A topic read on one of its person's devices is read on the other: Ana read it on her phone and
    // her desktop kept its unread badge until a reload. Its being read is told to whoever may have it
    // on screen, as a rename is — someone who sees all reading another person's included, so their
    // other device clears too.
    [Fact]
    public async Task ATopicReadOnOneDevice_IsToldToTheOthers()
    {
        var phone = await ConnectAsync(Fran);
        var desktop = await ConnectAsync(Fran);
        var olgasPhone = await ConnectAsync(Olga, "sees-all");
        var olgasDesktop = await ConnectAsync(Olga, "sees-all");
        var topic = await StartTopicAsync(phone, "Fran's plum jam");
        var heard = Listen(("desktop", desktop), ("olga's desktop", olgasDesktop));

        await olgasPhone.InvokeAsync("MarkTopicRead", topic.AgentId, topic.ChatId, topic.TopicId);
        await Eventually.Until(
            () => heard.About(topic.TopicId).Any(h => h.Who == "olga's desktop"), "olga's desktop to hear she read it");

        await phone.InvokeAsync("MarkTopicRead", topic.AgentId, topic.ChatId, topic.TopicId);
        await Eventually.Until(() => heard.About(topic.TopicId).Any(h => h.Who == "desktop"), "the desktop to hear it was read");
    }

    // A member reading a shared topic reads it for themselves alone: the owner's next page still
    // counts what they have not seen.
    [Fact]
    public async Task AMemberReadingASharedTopic_LeavesItUnreadForItsOwner()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var topic = await StartTopicAsync(fran, "Fran's plum jam");
        await fran.InvokeAsync("SetTopicShared", topic.AgentId, topic.ChatId, topic.TopicId, true);
        await _store.AppendMessagesAsync(
            new AgentKey(new ConversationIdentity(topic.ChatId, topic.ThreadId).ConversationId, _agent).ToString(),
            [new ChatMessage(ChatRole.User, "jam?"), new ChatMessage(ChatRole.Assistant, "plum")]);

        await laura.InvokeAsync("MarkTopicRead", topic.AgentId, topic.ChatId, topic.TopicId);

        var frans = (await fran.InvokeAsync<TopicPage>("GetTopicPage", _agent, "default", null, 50, false))
            .Topics.Single(t => t.TopicId == topic.TopicId);
        (frans.MessageCount - frans.ReadPosition).ShouldBe(2);
        var lauras = (await laura.InvokeAsync<TopicPage>("GetTopicPage", _agent, "default", null, 50, false))
            .Topics.Single(t => t.TopicId == topic.TopicId);
        (lauras.MessageCount - lauras.ReadPosition).ShouldBe(0);
    }

    // Each person's list is in the order they put it in, whoever's the topics are: moving one tells their other
    // pages where it now stands and changes nobody else's.
    [Fact]
    public async Task ATopicMoved_IsMovedOnEveryPageOfWhoeverMovedIt_AndInNobodyElsesList()
    {
        var phone = await ConnectAsync(Fran);
        var desktop = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var lauras = await StartTopicAsync(laura, "Laura's pear tart");
        await laura.InvokeAsync("SetTopicShared", lauras.AgentId, lauras.ChatId, lauras.TopicId, true);
        var frans = await StartTopicAsync(phone, "Fran's plum jam");
        await phone.InvokeAsync("SetTopicShared", frans.AgentId, frans.ChatId, frans.TopicId, true);
        var told = new ConcurrentQueue<TopicMetadata>();
        desktop.On<TopicChangedNotification>("OnTopicChanged", n => told.Enqueue(n.Topic!));

        await phone.InvokeAsync("MoveTopic", lauras.AgentId, lauras.ChatId, lauras.TopicId, (string?)null);

        (await RankedAsync(phone)).ShouldBe([lauras.TopicId, frans.TopicId]);
        (await RankedAsync(laura)).ShouldBe([frans.TopicId, lauras.TopicId]);
        await Eventually.Until(() => told.Any(t => t.ReadFor(Fran).Rank is not null), "the desktop to hear where it stands");
        var moved = told.Last(t => t.ReadFor(Fran).Rank is not null);
        moved.ReadFor(Fran).Place.CompareTo(frans.Place).ShouldBeGreaterThan(0);
        moved.ReadFor(Laura).Rank.ShouldBeNull();
    }

    [Fact]
    public async Task ATopicSomebodyDoesNotSee_IsNotTheirsToMove_NorToMoveAnotherAfter()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var frans = await StartTopicAsync(fran, "Fran's plum jam");
        var lauras = await StartTopicAsync(laura, "Laura's pear tart");

        (await Should.ThrowAsync<HubException>(() =>
                laura.InvokeAsync("MoveTopic", frans.AgentId, frans.ChatId, frans.TopicId, (string?)null)))
            .Message.ShouldContain(TopicRefusals.NoSuchConversation);
        (await Should.ThrowAsync<HubException>(() =>
                laura.InvokeAsync("MoveTopic", lauras.AgentId, lauras.ChatId, lauras.TopicId, frans.TopicId)))
            .Message.ShouldContain(TopicRefusals.ListChanged);
    }

    // Someone who sees all reads their own list unless they ask for more: "mine" is what they would see
    // without the grant, one person's is that person's alone, and a page from a client from before the
    // filter still lists everything.
    [Fact]
    public async Task SomeoneWhoSeesAll_ListsTheTopicsTheirFilterAdmits()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var olga = await ConnectAsync(Olga, "sees-all");
        var frans = await StartTopicAsync(fran, "Fran's plum jam");
        var lauras = await StartTopicAsync(laura, "Laura's pear tart");
        var olgas = await StartTopicAsync(olga, "Olga's fig roll");

        async Task<IEnumerable<string>> listed(TopicFilter filter) =>
            (await olga.InvokeAsync<TopicPage>("GetTopicPageFiltered", _agent, "default", null, 50, false, filter))
            .Topics.Select(t => t.TopicId).Where(id => id == frans.TopicId || id == lauras.TopicId || id == olgas.TopicId);

        (await listed(TopicFilter.Mine)).ShouldBe([olgas.TopicId]);
        (await listed(TopicFilter.Of(Fran))).ShouldBe([frans.TopicId]);
        // Which topics, not in what order: three started within the same few milliseconds tie on
        // their times, and a loaded run listed them in another order.
        (await listed(TopicFilter.Everyone)).ShouldBe([olgas.TopicId, lauras.TopicId, frans.TopicId], ignoreOrder: true);
        (await olga.InvokeAsync<TopicPage>("GetTopicPage", _agent, "default", null, 50, false))
            .Topics.Select(t => t.TopicId).ShouldContain(frans.TopicId);
    }

    [Fact]
    public async Task ASearch_FindsWhatTheFilterAdmits()
    {
        var fran = await ConnectAsync(Fran);
        var olga = await ConnectAsync(Olga, "sees-all");
        await StartTopicAsync(fran, "Quince paste, Fran's");
        var olgas = await StartTopicAsync(olga, "Quince paste, Olga's");

        var found = await olga.InvokeAsync<TopicPage>(
            "SearchTopicsFiltered", _agent, "quince", "default", null, 50, TopicFilter.Mine);

        found.Topics.Select(t => t.TopicId).ShouldBe([olgas.TopicId]);
    }

    // Whose topics someone who sees all may pick among: the household's other people. Anyone else is
    // named nobody — they see nobody's private topics to sort.
    [Fact]
    public async Task TheHouseholdsPeople_AreNamedToWhoeverSeesAllAlone()
    {
        var olga = await ConnectAsync(Olga, "sees-all");
        var laura = await ConnectAsync(Laura);

        (await olga.InvokeAsync<IReadOnlyList<HouseholdMemberName>>("GetHouseholdPeople"))
            .ShouldBe([new HouseholdMemberName(Fran, "Fran"), new HouseholdMemberName(Laura, "Laura")]);
        (await laura.InvokeAsync<IReadOnlyList<HouseholdMemberName>>("GetHouseholdPeople")).ShouldBeEmpty();
    }

    // Sharing is news for the whole space: whoever could not see the topic now can, and unsharing
    // tells them again so their list can let it go.
    [Fact]
    public async Task SharingOrUnsharing_IsToldToTheWholeSpace()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var heard = Listen(("laura", laura));
        var topic = await StartTopicAsync(fran, "Fran's plum jam");

        await fran.InvokeAsync("SetTopicShared", topic.AgentId, topic.ChatId, topic.TopicId, true);
        await Eventually.Until(() => heard.About(topic.TopicId).Any(h => h.Shared == true), "the share to reach the space");

        await fran.InvokeAsync("SetTopicShared", topic.AgentId, topic.ChatId, topic.TopicId, false);
        await Eventually.Until(() => heard.About(topic.TopicId).Any(h => h.Shared == false), "the unshare to reach the space");
    }

    // The review host decides whose a review copy is from the turn it shows, never from what the
    // channel says (ADR 0046): a person's turn gives a topic that person owns, and it reaches them
    // and whoever sees all alone.
    [Fact]
    public async Task APersonsReviewCopy_IsTheirsAlone()
    {
        var fran = await ConnectAsync(Fran);
        var laura = await ConnectAsync(Laura);
        var olga = await ConnectAsync(Olga, "sees-all");
        var heard = Listen(("fran", fran), ("laura", laura), ("olga", olga));

        await ShowReviewCopyAsync("31:41", new Principal("voice", Fran, new Account(Home, Fran)), "Fran");

        var topic = (await _store.GetTopicByChatIdAndThreadIdAsync(_agent, 31, 41)).ShouldNotBeNull();
        (topic.OwnerId, topic.TenantId, topic.Shared, topic.OwnerName).ShouldBe((Fran, Home, false, "Fran"));
        await Eventually.Until(() => heard.About(topic.TopicId).Count == 2, "the owner and whoever sees all to hear");
        await Eventually.Settle();
        heard.About(topic.TopicId).Select(h => h.Who).ShouldBe(["fran", "olga"], ignoreOrder: true);
        (await ListAsync(laura)).ShouldNotContain(topic.TopicId);
    }

    // A group's conversation is several people's, so its copy is nobody's and its household's to share.
    [Fact]
    public async Task AGroupsReviewCopy_IsTheHouseholds()
    {
        var laura = await ConnectAsync(Laura);
        var heard = Listen(("laura", laura));

        await ShowGroupsCopyAsync("32:42");

        var topic = (await _store.GetTopicByChatIdAndThreadIdAsync(_agent, 32, 42)).ShouldNotBeNull();
        (topic.OwnerId, topic.TenantId, topic.Shared).ShouldBe(((string?)null, Home, true));
        await Eventually.Until(() => heard.About(topic.TopicId).Count > 0, "the space to hear");
        (await ListAsync(laura)).ShouldContain(topic.TopicId);
    }

    // A copy for a turn acting for no account names no household — nothing here says which household's
    // space it would be shown in — so no household sees it, and nobody is told of it.
    [Fact]
    public async Task AReviewCopyForATurnActingForNoAccount_IsNoHouseholdsToSee()
    {
        var laura = await ConnectAsync(Laura);
        var heard = Listen(("laura", laura));

        await ShowReviewCopyAsync("34:44", new Principal("voice", "household"), "kitchen");

        var topic = (await _store.GetTopicByChatIdAndThreadIdAsync(_agent, 34, 44)).ShouldNotBeNull();
        topic.TenantId.ShouldBeNull();
        (await ListAsync(laura)).ShouldNotContain(topic.TopicId);
        await Eventually.Settle();
        heard.About(topic.TopicId).ShouldBeEmpty();
    }

    private Task<string> ShowReviewCopyAsync(string conversationId, Principal principal, string sender, bool group = false) =>
        CreateConversationTool.McpRun(
            _agent, "Meal estimate", sender, _app.Services,
            initialPrompt: "a plate of paella", address: null, existingConversationId: conversationId,
            principal: principal, group: group);

    // A Telegram group's turn, its sender Fran: a copy everyone of the household in the group wrote in.
    private Task<string> ShowGroupsCopyAsync(string conversationId) =>
        ShowReviewCopyAsync(conversationId, new Principal("telegram", Fran, new Account(Home, Fran)), "Fran", group: true);

    private ApprovalService Approvals => _app.Services.GetRequiredService<ApprovalService>();

    private AlertService Alerts => _app.Services.GetRequiredService<AlertService>();

    private static readonly IReadOnlyList<ToolApprovalRequest> _buy =
        [new ToolApprovalRequest("msg-1", "mcp__shop__buy", new Dictionary<string, object?>())];

    private sealed class Offers
    {
        private readonly List<(string Who, string ApprovalId)> _heard = [];

        public void Add(string who, string approvalId)
        {
            lock (_heard)
            {
                _heard.Add((who, approvalId));
            }
        }

        public int Count
        {
            get
            {
                lock (_heard)
                {
                    return _heard.Count;
                }
            }
        }

        public IReadOnlyList<string> Who(string approvalId)
        {
            lock (_heard)
            {
                return [.. _heard.Where(h => h.ApprovalId == approvalId).Select(h => h.Who)];
            }
        }
    }

    private static Offers ListenForOffers(params (string Who, HubConnection Connection)[] listeners)
    {
        var offers = new Offers();
        foreach (var (who, connection) in listeners)
        {
            connection.On<ApprovalOfferedNotification>("OnApprovalOffered", n => offers.Add(who, n.Request.ApprovalId));
        }

        return offers;
    }

    private sealed record Heard(string Who, string Topic, bool? Shared);

    // What each connection was told about topics, read under the lock the handlers write under.
    private sealed class Ears
    {
        private readonly List<Heard> _heard = [];

        public void Add(Heard heard)
        {
            lock (_heard)
            {
                _heard.Add(heard);
            }
        }

        public IReadOnlyList<Heard> About(string topicId)
        {
            lock (_heard)
            {
                return _heard.Where(h => h.Topic == topicId).ToList();
            }
        }
    }

    private static Ears Listen(params (string Who, HubConnection Connection)[] listeners)
    {
        var ears = new Ears();
        foreach (var (who, connection) in listeners)
        {
            connection.On<TopicChangedNotification>("OnTopicChanged",
                n => ears.Add(new Heard(who, n.TopicId, n.Topic?.Shared)));
        }

        return ears;
    }

    // Created the way the chat client creates one: a session over the conversation its id names,
    // then the topic saved as new.
    private async Task<TopicMetadata> StartTopicAsync(HubConnection connection, string name)
    {
        var topicId = ConversationIdGenerator.NewTopicId();
        var identity = ConversationIdGenerator.CreateFor(topicId);
        (await connection.InvokeAsync<bool>("StartSession", _agent, topicId, identity.ChatId, identity.ThreadId, name))
            .ShouldBeTrue();
        await connection.InvokeAsync("SaveTopic",
            new TopicMetadata(topicId, identity.ChatId, identity.ThreadId, _agent, name, DateTimeOffset.UtcNow, null), true);
        return (await _store.GetTopicAsync(Home, _agent, identity.ChatId, topicId)).ShouldNotBeNull();
    }

    private async Task<IReadOnlyList<string>> ListAsync(HubConnection connection) =>
        (await connection.InvokeAsync<TopicPage>("GetTopicPage", _agent, "default", null, 50, false))
        .Topics.Select(t => t.TopicId).ToList();

    private async Task<IReadOnlyList<string>> RankedAsync(HubConnection connection) =>
        (await connection.InvokeAsync<TopicPage>("GetRankedTopicPage", _agent, "default", null, TopicFilter.Everyone))
        .Topics.Select(t => t.TopicId).ToList();

    private async Task<IReadOnlyList<string>> SearchAsync(HubConnection connection, string query) =>
        (await connection.InvokeAsync<TopicPage>("SearchTopics", _agent, query, "default", null, 50))
        .Topics.Select(t => t.TopicId).ToList();

    private Task<IReadOnlyList<ChannelInboxItem>> ReceiveAsync() =>
        _inbox.ReceiveAsync("channel-signalr", TimeSpan.Zero, CancellationToken.None);

    private async Task<ChannelMessageNotification> SingleTurnAsync()
    {
        List<ChannelMessageNotification> turns = [];
        await Eventually.Until(async () =>
        {
            turns.AddRange((await ReceiveAsync()).Select(i => i.Message).OfType<ChannelMessageNotification>());
            return turns.Count > 0;
        }, "the turn to reach the agent");
        return turns.ShouldHaveSingleItem();
    }

    private Task<HubConnection> ConnectAsync(string userId, params string[] roles) =>
        ConnectInSpaceAsync(userId, "default", roles);

    private async Task<HubConnection> ConnectInSpaceAsync(string userId, string space, params string[] roles)
    {
        var server = _app.GetTestServer();
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, "hubs/chat"), options =>
            {
                options.HttpMessageHandlerFactory = _ => server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
                options.Headers[ForwardedAccount.UserHeader] = userId;
                options.Headers[ForwardedAccount.TenantHeader] = Home;
                options.Headers[ForwardedAccount.RolesHeader] = string.Join(',', ["member", .. roles]);
                options.Headers[ForwardedAccount.AssertionHeader] =
                    TestAssertions.Of(new Account(Home, userId), ChannelIds.SignalR, ["member", .. roles], sessionId: $"session-{userId}");
            })
            .Build();
        _connections.Add(connection);
        await connection.StartAsync();
        await connection.InvokeAsync("JoinSpace", space);
        return connection;
    }

    // Bounded, so a stream that never ends fails here instead of waiting for a reply.
    private static async Task ReadAllAsync(IAsyncEnumerable<ChatStreamMessage> stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await stream.ToListAsync(timeout.Token);
    }

    // Each person goes by their id with its first letter raised, their every session live and vouched
    // for as the service would.
    private sealed class NamedAccounts : ISessionAccounts
    {
        public Task<SessionStanding> SessionAsync(string userId, string sessionId, CancellationToken ct) =>
            Task.FromResult<SessionStanding>(new SessionStanding.Live(new ResolvedAccount(
                new Account(Home, userId), char.ToUpperInvariant(userId[0]) + userId[1..],
                TestAssertions.Of(new Account(Home, userId), ChannelIds.SignalR, sessionId: sessionId))));
    }
}