using System.Text.Json.Serialization;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs.Metrics;
using Infrastructure.Clients.Accounts;
using Infrastructure.Clients.Apps;
using Infrastructure.Clients.Push;
using Infrastructure.Clients.Voice;
using Infrastructure.Conversations;
using Infrastructure.Metrics;
using Infrastructure.StateManagers;
using Mcp.Hosting;
using McpChannelSignalR.Attachments;
using McpChannelSignalR.Hubs;
using McpChannelSignalR.McpTools;
using McpChannelSignalR.Services;
using McpChannelSignalR.Settings;
using Microsoft.AspNetCore.SignalR;
using StackExchange.Redis;

namespace McpChannelSignalR.Modules;

public static class ConfigModule
{
    public static IServiceCollection ConfigureChannel(this IServiceCollection services, ChannelSettings settings)
    {
        var redisMultiplexer = ConnectionMultiplexer.Connect(settings.RedisConnectionString);

        services
            .AddSingleton<IConnectionMultiplexer>(redisMultiplexer)
            .AddSingleton<MutableAgentCatalog>()
            .AddSingleton<IAgentCatalog>(sp => sp.GetRequiredService<MutableAgentCatalog>())
            .AddSingleton<IMutableAgentCatalog>(sp => sp.GetRequiredService<MutableAgentCatalog>())
            .AddSingleton(TimeProvider.System)
            .AddSingleton(settings.Retention)
            .AddSingleton<IThreadStateStore>(sp =>
                new RedisThreadStateStore(
                    sp.GetRequiredService<IConnectionMultiplexer>(),
                    settings.Retention,
                    sp.GetRequiredService<TimeProvider>()))
            .AddSingleton<IApprovalWaivers, RedisApprovalWaivers>()
            .AddSingleton<IConversationFactory, ConversationFactory>()
            .AddSingleton<StreamService>()
            .AddSingleton<IStreamService>(sp => sp.GetRequiredService<StreamService>())
            .AddSingleton<SessionService>()
            .AddSingleton<ISessionService>(sp => sp.GetRequiredService<SessionService>())
            .AddSingleton<ApprovalService>()
            .AddSingleton<IApprovalService>(sp => sp.GetRequiredService<ApprovalService>())
            .AddSingleton<AlertService>()
            .AddSingleton<IHubNotificationSender, SignalRHubNotificationSender>()
            .AddSingleton<IPushSubscriptionStore, RedisPushSubscriptionStore>()
            .AddSingleton(settings.Attachments)
            .AddMetricsPublishing("mcp-channel-signalr")
            .AddSingleton(settings.Dictation)
            .AddSingleton(settings.VoiceMode)
            // Whisper and Kokoro are each household's own, asked of its voice server through the relay.
            .AddHouseholdSpeech(
                settings.VoiceHub.BaseUrl, settings.Mcp.Audience, settings.Mcp.SharedSecret, VoiceChannels.Web,
                settings.Dictation.Transcription.RequestTimeout)
            .AddSingleton<SpeechAvailability>()
            .AddAccountResolver(settings.Accounts, settings.Mcp.SharedSecret)
            // A person's apps for WebChat's space switcher, from the apps server on the session's word.
            .AddPersonsApps(settings.AppsUrl, settings.AppsTimeout)
            // The household's spaces, asked with this server's own credential and its person's assertion.
            .AddHouseholdConfiguration(settings.Accounts, settings.Mcp.SharedSecret)
            .AddAssertionVerifier(settings.Accounts.JwksUrl, settings.Mcp.TokenVerification)
            .AddSingleton<AttachmentTickets>()
            .AddSingleton<IConversationLiveness, AgentConversationLiveness>()
            .AddSingleton<AttachmentStore>()
            .AddSingleton<AttachmentService>()
            .AddHostedService<AttachmentSweeper>()
            .AddHostedService<QueueDispatcher>()
            .AddHostedService<LostReplies>()
            .AddHostedService<HouseholdAgentsAnnouncer>()
            .AddHostedService<EndedSessionsListener>();

        if (settings.WebPush?.IsConfigured == true)
        {
            var webPush = settings.WebPush;
            services
                .AddHttpClient()
                .AddSingleton<IPushMessageSender>(sp =>
                    new ModernWebPushSender(
                        sp.GetRequiredService<IHttpClientFactory>().CreateClient("WebPush"),
                        webPush.PublicKey!,
                        webPush.PrivateKey!,
                        webPush.Subject!))
                .AddSingleton<IPushNotificationService, WebPushNotificationService>();
        }
        else
        {
            services.AddSingleton<IPushNotificationService, NullPushNotificationService>();
        }

        services.AddChatSignalR();

        services
            .AddMcpHost(settings)
            .WithTools<SendReplyTool>()
            .WithTools<RequestApprovalTool>()
            .WithTools<OfferApprovalTool>()
            .WithTools<SettleApprovalTool>()
            .WithTools<AskQuestionTool>()
            .WithTools<OfferAlertTool>()
            .WithTools<SettleAlertTool>()
            .WithTools<SettleStopTool>()
            .WithTools<CreateConversationTool>()
            // This server's own register_agents, not the shared catalog-writing one: registration
            // here also broadcasts OnAgentsUpdated so WebChat refreshes live.
            .WithTools<McpTools.RegisterAgentsTool>()
            .WithTools<FetchAttachmentTool>()
            .WithTools<StoreAttachmentTool>()
            // Broadcast: a subscriber that is idle but not yet pruned still receives, so a brief
            // agent gap does not lose a message the browser has already been told was sent.
            .AddChannelServer(DeliveryPolicy.Broadcast);

        return services;
    }

    // How long a browser may go silent before the server calls it gone. The default thirty seconds
    // is shorter than a person picking a photo on a phone: the picker holds the page down, a frozen
    // page sends no keepalive, and the connection dies mid-pick. Two minutes is the browser's own
    // tolerance for a silent server (six minutes, keepalive every ten seconds) read from this side,
    // and costs nothing to hold — this hub keeps no per-connection state to release.
    private static readonly TimeSpan _frozenPageTolerance = TimeSpan.FromMinutes(2);

    // The most the hub takes in one message, past which it closes the connection. SignalR's own 32 KB is
    // less than a page coming back to a long reply sends: it names every message of the stream it was
    // handed (StreamSeen), a hundred bytes each, up to StreamBuffer.Ceiling of them.
    internal const long MaxReceiveBytes = 1024 * 1024;

    // The registration guard rides with the hub's own options, so wherever the hub is served it is
    // served behind it. The hub's turns and queue news are registered with it, once, since the queue
    // dispatcher sends what the hub queued through the same ones.
    internal static IServiceCollection AddChatSignalR(this IServiceCollection services) =>
        services.AddSingleton<AccountConnections>()
            .AddSingleton<SessionConnections>()
            .AddSingleton<PersonTurns>()
            .AddSingleton<QueueNews>()
            .AddSingleton<StopNews>()
            .AddSingleton<RecentSends>()
            .AddSingleton<TopicBeginnings>()
            .AddSignalR(options =>
            {
                options.ClientTimeoutInterval = _frozenPageTolerance;
                options.MaximumReceiveMessageSize = MaxReceiveBytes;
            })
            .AddHubOptions<ChatHub>(options => options.AddFilter<SignedInConnectionFilter>())
            // A field with nothing in it is left out, which every page reads as that same nothing: a piece of a
            // reply is a few words among a dozen such fields.
            .AddJsonProtocol(json =>
                json.PayloadSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)
            .Services;
}