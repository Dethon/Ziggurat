using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using WebChat.Client;
using WebChat.Client.Contracts;
using WebChat.Client.Extensions;
using WebChat.Client.Services;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State.Alert;
using WebChat.Client.State.Approval;
using WebChat.Client.State.Effects;
using WebChat.Client.State.Hub;
using WebChat.Client.State.Pipeline;
using WebChat.Client.State.Question;
using WebChat.Client.State.Usage;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddScoped(_ => new HttpClient { BaseAddress = new Uri(builder.HostEnvironment.BaseAddress) });

builder.Services.AddScoped<IHubEventDispatcher, HubEventDispatcher>();
builder.Services.AddScoped<ConnectionEventDispatcher>();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddWebChatLiveConnection();

builder.Services.AddScoped<IChatSessionService, ChatSessionService>();
builder.Services.AddScoped<IChatMessagingService, ChatMessagingService>();
builder.Services.AddScoped<ITopicService, TopicService>();
builder.Services.AddScoped<IAgentService, AgentService>();
builder.Services.AddScoped<IApprovalService, ApprovalService>();
builder.Services.AddScoped<IAlertService, AlertService>();
builder.Services.AddScoped<AttachmentEndpointResolver>();
builder.Services.AddScoped<IAttachmentService, AttachmentService>();
builder.Services.AddScoped<IAttachmentUploader, HttpAttachmentUploader>();
builder.Services.AddScoped<IDictationService, DictationService>();
builder.Services.AddScoped<IDictationBridge, JsDictationBridge>();
builder.Services.AddScoped<IVoiceModeService, VoiceModeService>();
builder.Services.AddScoped<IVoiceModeBridge, JsVoiceModeBridge>();
builder.Services.AddScoped<ApprovalResponder>();
builder.Services.AddScoped<QuestionResponder>();
builder.Services.AddScoped<AlertDismisser>();

builder.Services.AddScoped<ILocalStorageService, LocalStorageService>();
builder.Services.AddScoped<IOpenTopicMemory, OpenTopicMemory>();
builder.Services.AddScoped<ILaunchLink, LaunchLink>();
builder.Services.AddScoped<ILastVisitStorage, LastVisitStorage>();
builder.Services.AddScoped<IPageReload, PageReload>();
builder.Services.AddScoped<IPageVisibility, PageVisibility>();
builder.Services.AddScoped<IAccountService, AccountService>();

builder.Services.AddWebChatStores();
builder.Services.AddWebChatEffects();
builder.Services.AddWebChatAdmin();

builder.Services.AddScoped<TopicStreams>();
builder.Services.AddScoped<IStreamingService, StreamingService>();
builder.Services.AddScoped<StreamResumeService>();
builder.Services.AddScoped<IStreamResumeService>(sp => sp.GetRequiredService<StreamResumeService>());
builder.Services.AddScoped<IMessagePipeline, MessagePipeline>();

builder.Services.AddScoped<PushNotificationService>();
builder.Services.AddScoped<IPushSubscriptionService>(sp => sp.GetRequiredService<PushNotificationService>());
builder.Services.AddScoped<IShownNotifications, ShownNotifications>();

var app = builder.Build();

// Activate effects that need to run at startup
// Made before any page is: a question asked while the person is on another page has no card to make it.
_ = app.Services.GetRequiredService<QuestionStore>();
// As the question's: a conversation's usage read while its pill is not drawn has nowhere else to be kept.
_ = app.Services.GetRequiredService<UsageStore>();
_ = app.Services.GetRequiredService<SessionRecoveryEffect>();
_ = app.Services.GetRequiredService<ReconnectionEffect>();
_ = app.Services.GetRequiredService<SendMessageEffect>();
_ = app.Services.GetRequiredService<TopicSelectionEffect>();
_ = app.Services.GetRequiredService<OpenTopicEffect>();
_ = app.Services.GetRequiredService<TopicDeleteEffect>();
_ = app.Services.GetRequiredService<HistoryEditEffect>();
_ = app.Services.GetRequiredService<TopicPagingEffect>();
_ = app.Services.GetRequiredService<TopicFilterEffect>();
_ = app.Services.GetRequiredService<LastVisitEffect>();
_ = app.Services.GetRequiredService<InitializationEffect>();
_ = app.Services.GetRequiredService<OfferedApprovalsEffect>();
_ = app.Services.GetRequiredService<WaitingQuestionsEffect>();
_ = app.Services.GetRequiredService<RingingAlertsEffect>();
_ = app.Services.GetRequiredService<QueueEffect>();
_ = app.Services.GetRequiredService<ConversationUsageEffect>();
_ = app.Services.GetRequiredService<ReplyStepsEffect>();
_ = app.Services.GetRequiredService<ReturnedMessagesEffect>();
_ = app.Services.GetRequiredService<ShownNotificationsEffect>();
_ = app.Services.GetRequiredService<AgentSelectionEffect>();
_ = app.Services.GetRequiredService<AccessChangedEffect>();
_ = app.Services.GetRequiredService<UserIdentityEffect>();
_ = app.Services.GetRequiredService<SpaceEffect>();
_ = app.Services.GetRequiredService<AgentActivityEffect>();
_ = app.Services.GetRequiredService<AgentSettingsEffect>();
_ = app.Services.GetRequiredService<StreamResumeEffect>();
_ = app.Services.GetRequiredService<AttachmentEffect>();
_ = app.Services.GetRequiredService<DictationEffect>();
_ = app.Services.GetRequiredService<VoiceModeEffect>();
_ = app.Services.GetRequiredService<TopicRenameEffect>();
_ = app.Services.GetRequiredService<TopicShareEffect>();
_ = app.Services.GetRequiredService<TopicArchiveEffect>();
_ = app.Services.GetRequiredService<TopicConfigEffect>();
_ = app.Services.GetRequiredService<HouseholdSettingsEffect>();
_ = app.Services.GetRequiredService<HouseholdKeysEffect>();
_ = app.Services.GetRequiredService<OnboardingEffect>();
_ = app.Services.GetRequiredService<HouseholdAgentsEffect>();
_ = app.Services.GetRequiredService<HouseholdMembersEffect>();
_ = app.Services.GetRequiredService<HouseholdFeaturesEffect>();
_ = app.Services.GetRequiredService<HouseholdSpacesEffect>();
_ = app.Services.GetRequiredService<HouseholdAppAsksEffect>();
_ = app.Services.GetRequiredService<HouseholdAppStorageEffect>();
_ = app.Services.GetRequiredService<HouseholdServersEffect>();
_ = app.Services.GetRequiredService<HouseholdUsageEffect>();

await app.RunAsync();