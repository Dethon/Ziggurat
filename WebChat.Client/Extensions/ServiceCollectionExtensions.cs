using WebChat.Client.Contracts;
using WebChat.Client.Services;
using WebChat.Client.Services.Streaming;
using WebChat.Client.State;
using WebChat.Client.State.Admin;
using WebChat.Client.State.AgentActivity;
using WebChat.Client.State.AgentSettings;
using WebChat.Client.State.Alert;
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

namespace WebChat.Client.Extensions;

public static class ServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddWebChatStores()
        {
            services.AddScoped<Dispatcher>();
            services.AddScoped<IDispatcher>(sp => sp.GetRequiredService<Dispatcher>());

            services.AddScoped<TopicsStore>();
            services.AddScoped<MessagesStore>();
            services.AddScoped<StreamingStore>();
            services.AddScoped<ConnectionStore>();
            services.AddScoped<ShownConnection>();
            services.AddScoped<ApprovalStore>();
            services.AddScoped<ApprovalWaiverStore>();
            services.AddScoped<QuestionStore>();
            services.AddScoped<WebChat.Client.Components.Chat.ImageViewer>();
            services.AddScoped<AlertStore>();
            services.AddScoped<UserIdentityStore>();
            services.AddScoped<ToastStore>();
            services.AddScoped<AgentSettingsStore>();
            services.AddScoped<SpaceStore>();
            services.AddScoped<AgentActivityStore>();
            services.AddScoped<ComposerStore>();
            services.AddScoped<VoiceModeStore>();
            services.AddScoped<QueueStore>();
            services.AddScoped<UsageStore>();
            services.AddScoped<NewConversation>();
            services.AddScoped<OpenConversation>();
            services.AddScoped<AskAcrossRenewal>();

            services.AddScoped<RenderCoordinator>();

            services.AddScoped<ConfigService>();
            services.AddScoped<IConfigService>(sp => sp.GetRequiredService<ConfigService>());

            return services;
        }

        // The household's admin area: its client of the admin API, its pages' stores and their effects.
        // Apart from the chat's own stores and effects, which run with no admin area at all.
        public IServiceCollection AddWebChatAdmin()
        {
            services.AddScoped<IAdminService, AdminService>();
            services.AddScoped<HouseholdSettingsStore>();
            services.AddScoped<HouseholdSettingsEffect>();
            services.AddScoped<HouseholdKeysStore>();
            services.AddScoped<HouseholdKeysEffect>();
            services.AddScoped<OnboardingEffect>();
            services.AddScoped<HouseholdAgentsStore>();
            services.AddScoped<HouseholdAgentsEffect>();
            services.AddScoped<HouseholdMembersStore>();
            services.AddScoped<HouseholdMembersEffect>();
            services.AddScoped<HouseholdFeaturesStore>();
            services.AddScoped<HouseholdFeaturesEffect>();
            services.AddScoped<HouseholdSpacesStore>();
            services.AddScoped<HouseholdSpacesEffect>();
            services.AddScoped<HouseholdAppAsksStore>();
            services.AddScoped<HouseholdAppAsksEffect>();
            services.AddScoped<HouseholdAppStorageStore>();
            services.AddScoped<HouseholdAppStorageEffect>();
            services.AddScoped<HouseholdServersStore>();
            services.AddScoped<HouseholdServersEffect>();
            services.AddScoped<HouseholdUsageStore>();
            services.AddScoped<HouseholdUsageEffect>();

            return services;
        }

        public IServiceCollection AddWebChatLiveConnection()
        {
            services.AddScoped<IHubConnectionFactory, SignalRHubConnectionFactory>();
            services.AddScoped<IHubEventBinder, HubEventBinder>();
            services.AddScoped<ISessionRecovery, SessionRecovery>();

            services.AddScoped<IChatLiveConnection, ChatLiveConnection>();

            return services;
        }

        // Sending a turn and following a reply.
        public IServiceCollection AddWebChatStreaming()
        {
            services.AddScoped<TopicStreams>();
            services.AddScoped<ConversationReads>();
            services.AddScoped<StreamResumeService>();
            services.AddScoped<IStreamResumeService>(sp => sp.GetRequiredService<StreamResumeService>());
            services.AddScoped<TurnSender>();

            return services;
        }

        public IServiceCollection AddWebChatEffects()
        {
            // Registration order sequences nothing here, and nothing needs it to. Effects are
            // constructed in the order Program.cs resolves them, each subscribes to the epoch
            // on its own, and recovery's own work is detached — so recovery and catch-up
            // overlap by design. No hub method catch-up calls requires the client to have
            // registered first: only SendTurn and the push verbs do, and
            // those are user actions, not catch-up.
            services.AddScoped<SessionRecoveryEffect>();
            services.AddScoped<ReconnectionEffect>();
            services.AddScoped<SendMessageEffect>();
            services.AddScoped<TopicSelectionEffect>();
            services.AddScoped<OpenTopicEffect>();
            services.AddScoped<TopicDeleteEffect>();
            services.AddScoped<HistoryEditEffect>();
            services.AddScoped<TopicListReader>();
            services.AddScoped<TopicPagingEffect>();
            services.AddScoped<TopicFilterEffect>();
            services.AddScoped<InitializationEffect>();
            services.AddScoped<LastVisitEffect>();
            services.AddScoped<AgentSelectionEffect>();
            services.AddScoped<AccessChangedEffect>();
            services.AddScoped<UserIdentityEffect>();
            services.AddScoped<SpaceEffect>();
            services.AddScoped<AgentActivityEffect>();
            services.AddScoped<AgentSettingsEffect>();
            services.AddScoped<StreamResumeEffect>();
            services.AddScoped<AttachmentEffect>();
            services.AddScoped<DictationEffect>();
            services.AddScoped<VoiceModeEffect>();
            services.AddScoped<TopicRenameEffect>();
            services.AddScoped<TopicShareEffect>();
            services.AddScoped<TopicArchiveEffect>();
            services.AddScoped<TopicMoveEffect>();
            services.AddScoped<TopicConfigEffect>();
            services.AddScoped<ApprovalWaiverEffect>();
            services.AddScoped<WaitingApprovalsEffect>();
            services.AddScoped<WaitingQuestionsEffect>();
            services.AddScoped<RingingAlertsEffect>();
            services.AddScoped<QueueEffect>();
            services.AddScoped<ConversationUsageEffect>();
            services.AddScoped<ReplyStepsEffect>();
            services.AddScoped<ReturnedMessagesEffect>();
            services.AddScoped<SideChatEffect>();
            services.AddScoped<SideChatPage>();
            services.AddScoped<ShownNotificationsEffect>();

            return services;
        }
    }
}