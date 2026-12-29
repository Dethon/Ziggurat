using Domain.DTOs.Channel;
using Domain.DTOs.Household;
using Domain.DTOs.WebChat;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Moq;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Services;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State;
using WebChat.Client.State.AgentActivity;
using WebChat.Client.State.AgentSettings;
using WebChat.Client.State.Approval;
using WebChat.Client.State.Composer;
using WebChat.Client.State.Connection;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Hub;
using WebChat.Client.State.Messages;
using WebChat.Client.State.Question;
using WebChat.Client.State.Queue;
using WebChat.Client.State.Space;
using WebChat.Client.State.Streaming;
using WebChat.Client.State.Toast;
using WebChat.Client.State.Topics;
using WebChat.Client.State.Usage;
using WebChat.Client.State.UserIdentity;
using WebChat.Client.State.VoiceMode;

namespace Tests.Unit.WebChat.Client.Fixtures;

// The whole client over one seam. The transport is scripted; the live connection, the six
// calling services, the effects, the dispatcher and the stores are the real ones, wired by
// the same registration extensions Program.cs uses. That is what makes a wiring defect —
// a service that drops not live on the floor instead of passing it up — fail a test here.
public sealed class ScriptedChatClient : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;
    private readonly string _startUri;

    // The address the app was opened at: a notification's tap names a conversation in it.
    public ScriptedChatClient(string startUri = "http://localhost/")
    {
        _startUri = startUri;
        _provider = BuildRegistrations().BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true });
        _scope = _provider.CreateAsyncScope();

        Factory.CreateBehavior = () =>
        {
            var connection = new FakeHubConnection();
            ApplyDefaultAnswers(connection);
            return connection;
        };

        // A store registers its reducer in its constructor and an effect its handler, so
        // anything left unresolved silently ignores every dispatch. In the browser the
        // components resolve the stores; here nothing would until an assertion asked for one.
        new[]
        {
            typeof(TopicsStore), typeof(MessagesStore), typeof(StreamingStore), typeof(ConnectionStore),
            typeof(ApprovalStore), typeof(UserIdentityStore), typeof(ToastStore), typeof(AgentSettingsStore),
            typeof(SpaceStore), typeof(AgentActivityStore), typeof(ComposerStore), typeof(QueueStore), typeof(VoiceModeStore),
            typeof(SessionRecoveryEffect), typeof(ReconnectionEffect), typeof(SendMessageEffect),
            typeof(TopicSelectionEffect), typeof(OpenTopicEffect), typeof(TopicDeleteEffect), typeof(InitializationEffect),
            typeof(AgentSelectionEffect), typeof(UserIdentityEffect), typeof(SpaceEffect),
            typeof(AgentActivityEffect), typeof(AgentSettingsEffect), typeof(StreamResumeEffect),
            typeof(AttachmentEffect), typeof(DictationEffect), typeof(VoiceModeEffect), typeof(TopicRenameEffect),
            typeof(TopicShareEffect), typeof(TopicArchiveEffect), typeof(TopicMoveEffect), typeof(TopicConfigEffect), typeof(QueueEffect), typeof(ReturnedMessagesEffect),
            typeof(SideChatEffect),
            typeof(UsageStore), typeof(ConversationUsageEffect), typeof(ReplyStepsEffect),
            typeof(ApprovalWaiverStore), typeof(ApprovalWaiverEffect), typeof(LastVisitEffect)
        }.ToList().ForEach(type => Services.GetRequiredService(type));
    }

    private IServiceProvider Services => _scope.ServiceProvider;

    public FakeHubConnectionFactory Factory { get; } = new();

    // The rebuild path waits between attempts on this clock. Left as TimeProvider.System those
    // waits are real — a connection that never comes back costs three 500ms retries before the
    // toast is dispatched — so a test asserting on that toast was racing 1.5s of wall clock it
    // could not see. Armed, the test advances onto each retry once the code has actually parked
    // on it, which is both deterministic and instant.
    public ArmedClock Clock { get; } = new();

    public FakeLastVisitStorage LastVisit { get; } = new();

    public FakeConfigService ConfigService { get; } = new();

    public FakeLocalStorageService LocalStorage { get; } = new();

    public FakeAccountService Accounts { get; } = new();

    public IChatLiveConnection LiveConnection => Services.GetRequiredService<IChatLiveConnection>();

    public IDispatcher Dispatcher => Services.GetRequiredService<IDispatcher>();

    public TopicsStore Topics => Services.GetRequiredService<TopicsStore>();

    public MessagesStore Messages => Services.GetRequiredService<MessagesStore>();

    public StreamingStore Streaming => Services.GetRequiredService<StreamingStore>();

    public ToastStore Toasts => Services.GetRequiredService<ToastStore>();

    public ApprovalStore Approvals => Services.GetRequiredService<ApprovalStore>();

    public ConnectionStore Connection => Services.GetRequiredService<ConnectionStore>();

    public SpaceStore Space => Services.GetRequiredService<SpaceStore>();

    public ComposerStore Composer => Services.GetRequiredService<ComposerStore>();

    public FakeAttachmentUploader Uploader { get; } = new();

    public FakeDictationBridge Dictation { get; } = new();

    public FakeVoiceModeBridge Voice { get; } = new();

    public UserIdentityStore UserIdentity => Services.GetRequiredService<UserIdentityStore>();

    public T Service<T>() where T : notnull => Services.GetRequiredService<T>();

    // The transport the live connection is holding right now. A rebuild replaces it, so read
    // it again rather than caching one across a reconnect.
    public FakeHubConnection Transport => Factory.Created[^1];

    public async Task<FakeHubConnection> ConnectAsync()
    {
        await LiveConnection.ConnectAsync();
        return Transport;
    }

    // Between connections: the transport is there and cannot carry a call. This is the state
    // the old null guards never covered, so it is the one worth putting tests in.
    public void GoNotLive() => Transport.State = HubConnectionState.Reconnecting;

    public void GoLive() => Transport.State = HubConnectionState.Connected;

    // Not live, and no new connection starts: what telling the person is for.
    public void LoseTheServer()
    {
        GoNotLive();
        Factory.CreateBehavior = () => new FakeHubConnection
        {
            StartBehavior = _ => throw new HttpRequestException("unreachable")
        };
    }

    // The rebuild gives up only after its retries, each parked on the clock.
    public async Task GiveUpRebuildingAsync()
    {
        var retry = TimeSpan.FromMilliseconds(500);
        await Clock.AdvancePastAsync(retry);
        await Clock.AdvancePastAsync(retry, previously: 1);
        await Clock.AdvancePastAsync(retry, previously: 2);
    }

    // A send gives up only after its hold, which asks for the connection again and again on the same clock.
    public async Task GiveUpHoldingAsync()
    {
        for (var waits = 0; waits < 200 && Toasts.State.Toasts.Count == 0; waits++)
        {
            Clock.Advance(TimeSpan.FromMilliseconds(500));
            await Task.Delay(5);
        }
    }

    // As the save goes out the connection stops being live, and the call fails on the wire.
    public void CutOffTheSave(Action andThen) => CutOffTheSave(Transport, andThen);

    // Each of this many connections in a row, from the one held now, is renewed as the save goes out on it.
    public void CutOffTheSaveByRenewals(int renewals)
    {
        CutOffTheSave(Transport, GoNotLive);
        var ordinary = Factory.CreateBehavior;
        var left = renewals - 1;
        Factory.CreateBehavior = () =>
        {
            var connection = ordinary();
            if (left-- > 0)
            {
                CutOffTheSave(connection, GoNotLive);
            }

            return connection;
        };
    }

    private static void CutOffTheSave(FakeHubConnection on, Action andThen) =>
        on.Answer("SaveTopic", _ =>
        {
            andThen();
            throw new IOException("the connection was renewed");
        });

    private ServiceCollection BuildRegistrations()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(Clock);
        services.AddScoped<NavigationManager>(_ => new FakeNavigationManager(_startUri));
        services.AddScoped(_ => new Mock<IJSRuntime>().Object);

        services.AddScoped<IHubEventDispatcher, HubEventDispatcher>();
        services.AddScoped<ConnectionEventDispatcher>();

        services.AddWebChatLiveConnection();

        services.AddScoped<IChatSessionService, ChatSessionService>();
        services.AddScoped<IChatMessagingService, ChatMessagingService>();
        services.AddScoped<ITopicService, TopicService>();
        services.AddScoped<IAgentService, AgentService>();
        services.AddScoped<IApprovalService, ApprovalService>();
        services.AddScoped<ChannelEndpointResolver>();
        services.AddScoped<IAttachmentService, AttachmentService>();
        services.AddScoped<IDictationService, DictationService>();
        services.AddScoped<IVoiceModeService, VoiceModeService>();
        services.AddScoped<ApprovalResponder>();
        services.AddScoped<QuestionResponder>();

        services.AddWebChatStores();
        services.AddWebChatEffects();

        services.AddWebChatStreaming();

        // Substituted last so they win: only the browser and the transport are fake.
        services.AddScoped<IHubConnectionFactory>(_ => Factory);
        services.AddScoped<IConfigService>(_ => ConfigService);
        services.AddScoped<ILocalStorageService>(_ => LocalStorage);
        services.AddScoped<IOpenTopicMemory>(_ => new FakeOpenTopicMemory());
        services.AddScoped<ILaunchLink, LaunchLink>();
        services.AddScoped<ILastVisitStorage>(_ => LastVisit);
        services.AddScoped<IPageReload>(_ => new FakePageReload());
        services.AddScoped<IPageVisibility>(_ => new FakePageVisibility());
        services.AddScoped<IAccountService>(_ => Accounts);
        services.AddScoped<IPushSubscriptionService>(_ => new FakePushSubscriptionService());
        services.AddScoped<IAttachmentUploader>(_ => Uploader);
        services.AddScoped<IDictationBridge>(_ => Dictation);
        services.AddScoped<IVoiceModeBridge>(_ => Voice);

        return services;
    }

    // A call nobody scripted still has to come back with something usable, or a test about
    // one call fails inside an unrelated one. These are the empty-but-live answers.
    private static void ApplyDefaultAnswers(FakeHubConnection connection)
    {
        connection.Answer("GetRankedTopicPage", new TopicPage([], null));
        connection.Answer("GetTopicPageFiltered", new TopicPage([], null));
        connection.Answer("GetSideChats", new TopicPage([], null));
        connection.Answer("GetHistoryOutline", (IReadOnlyList<ChatHistoryMessage>)[]);
        connection.Answer("GetAgents", (IReadOnlyList<AgentCatalogEntry>)[]);
        // A household that saved no spaces has the one default space, and a test's hearth beside it.
        connection.Answer("GetSpaces", (IReadOnlyList<HouseholdSpace>)
            [HouseholdSpace.Default, HouseholdSpace.Default with { Slug = "hearth", Name = "Hearth", Order = 1 }]);
        connection.Answer("GetSpacesAndApps", (IReadOnlyList<SwitcherEntry>)
            [new SwitcherEntry("Main", HouseholdSpace.Default.AccentColor, "default", null), new SwitcherEntry("Hearth", HouseholdSpace.Default.AccentColor, "hearth", null)]);
        connection.Answer("GetStreamState", (object?)null);
        connection.Answer("GetPendingApprovalsForTopic", (IReadOnlyList<ToolApprovalRequestMessage>)[]);
        connection.Answer("StartSession", true);
        connection.Answer("GetAttachmentLimits", new AttachmentLimits(
            25L * 1024 * 1024, 10, ["image/png", "image/jpeg", "application/pdf"]));
        connection.Answer("CreateUploadTicket",
            new UploadTicket("ticket-1", DateTimeOffset.UtcNow.AddMinutes(15)));
        connection.Answer("CreateDictationTicket",
            new DictationTicket("dictation-ticket-1", DateTimeOffset.UtcNow.AddMinutes(15)));
        connection.Answer("HasSpeech", true);
        connection.Answer("CreateAttachmentDownload",
            (object?[] args) => new AttachmentDownload(
                $"/api/attachments/{args[0]}?ticket=download-1", DateTimeOffset.UtcNow.AddMinutes(15)));
        connection.Answer("SendTurn", new SendReceipt(SendOutcome.Started, Stream: 1));
        connection.Answer("TakeReturned", (IReadOnlyList<ReturnedMessage>)[]);
        connection.Answer("TakeUnshared", (IReadOnlyList<ReturnedMessage>)[]);
        connection.Answer("RespondToApprovalAsync", true);
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        await _provider.DisposeAsync();
    }
}