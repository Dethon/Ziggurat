using Domain.Agents;
using Domain.Contracts;
using Domain.Prompts;
using Domain.Tools.Files;
using Infrastructure.Clients.Accounts;
using Infrastructure.Clients.Push;
using Infrastructure.Metrics;
using Infrastructure.StateManagers;
using Infrastructure.Utils;
using Mcp.Hosting;
using McpServerApps.Asks;
using McpServerApps.Background;
using McpServerApps.Calls;
using McpServerApps.Checks;
using McpServerApps.Egress;
using McpServerApps.Notifications;
using McpServerApps.Serving;
using McpServerApps.Settings;
using McpServerApps.Store;
using McpServerApps.Vfs;
using McpServerApps.ViewerSettings;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace McpServerApps.Modules;

public static class ConfigModule
{
    public static IServiceCollection ConfigureApps(this IServiceCollection services, AppsSettings settings)
    {
        services
            .AddSingleton(TimeProvider.System)
            .AddSingleton(sp => new BuiltAppStore(settings, sp.GetRequiredService<TimeProvider>()))
            .AddSingleton<WorkingCopies>()
            .AddSingleton<AppSessions>()
            .AddSingleton<AppViewers>()
            .AddSingleton<SessionRenewals>()
            // Who turned an app's notifications on, and telling them where WebChat's reach them.
            .AddSingleton<AppStandings>()
            .AddSingleton<BackgroundStates>()
            .AddSingleton<NotificationChoices>()
            .AddSingleton<WebChatDevices>()
            .AddSingleton<NotificationCounts>()
            .AddSingleton<AppNotifier>()
            .AddSingleton<IPageCallKind, NotificationRequests>()
            // What each viewer picks in an app.
            .AddSingleton<ViewerSettingsStore>()
            .AddSingleton<AccessEndings>()
            .AddSingleton<IPageCallKind, ViewerSettingsRequests>()
            // What an app's pages report went wrong, kept per app beside its repository.
            .AddSingleton<AppErrorLog>()
            .AddSingleton<IPageCallKind, AppErrorReports>()
            .AddAppPages(settings.Listeners)
            // The household's published apps, for its owners' spaces page on the accounts service.
            .AddPublishedAppsListing(settings.Listeners)
            .AddPersonsAppsListing(settings.Listeners)
            // A built app's reads and writes, handed to the agent with this server's own credential (AgentCalls).
            .AddHttpClient<AgentCalls>(client => client.Timeout = TimeSpan.FromSeconds(30)).Services
            .AddSingleton<IPageCallKind, HouseholdCalls>()
            // A built app's asks, sent to its building agent on this server's own channel and waited on whole.
            .AddSingleton<AskConversations>()
            .AddSingleton<AskCaps>()
            .AddSingleton<AskCounts>()
            .AddSingleton<RunningAsks>()
            .AddSingleton<AgentAsks>()
            .AddSingleton<IPageCallKind>(sp => sp.GetRequiredService<AgentAsks>())
            // The one way this server reaches an address an app chose.
            .AddSingleton<IEgressNetwork, SystemEgressNetwork>()
            .AddSingleton<PublicDialler>()
            // A background script's runs, the timer's (below) and a check's.
            .AddSingleton<RunnerTurns>()
            .AddSingleton<ScriptRunner>()
            .AddSingleton<BackgroundCalls>()
            .AddSingleton<BackgroundChecks>()
            .AddSingleton(sp => new ScriptFetches(
                ScriptFetches.HandlerOn(sp.GetRequiredService<PublicDialler>()), settings))
            // A check runs the preview in a browser of its own, as the person whose turn asked.
            .AddSingleton<CheckDriver>()
            .AddSingleton<AppChecks>()
            // The models an ask's turn may be switched to, from the catalogue the agent registers on connect:
            // what a publish holds a manifest's model to.
            .AddSingleton<MutableAgentCatalog>()
            .AddSingleton<IAgentCatalog>(sp => sp.GetRequiredService<MutableAgentCatalog>())
            .AddSingleton<IMutableAgentCatalog>(sp => sp.GetRequiredService<MutableAgentCatalog>())
            .AddSingleton<AskModels>()
            .AddSingleton<StorageLimits>()
            .AddSingleton(sp => new AppsFileSystem(
                sp.GetRequiredService<BuiltAppStore>(), sp.GetRequiredService<WorkingCopies>(), sp.GetRequiredService<StorageLimits>(),
                sp.GetRequiredService<AppChecks>(), sp.GetRequiredService<AskModels>(), sp.GetRequiredService<AppErrorLog>(),
                // On the volume its files end on, among what is beside the households there.
                new ArrivingFiles(settings.StoragePath, sp.GetRequiredService<TimeProvider>()),
                settings.AppsDomain, settings.Background.MaxScriptBytes))
            // The calling household's agent names, asked with this server's own credential on the
            // call's token: only the household's own agents build apps. A save is heard on Redis when
            // the server has it; without, a renamed or added agent reaches it when its kept answer runs out.
            .AddHouseholdConfiguration(settings.Accounts, settings.Mcp.SharedSecret)
            // The app sign-in's code redeemed and an app session renewed, with the same credential, and
            // the `apps` assertions they answer verified against the accounts service's keys.
            .AddAccountResolver(settings.Accounts, settings.Mcp.SharedSecret)
            .AddAssertionVerifier(settings.Accounts.JwksUrl, settings.Mcp.TokenVerification);

        // A push service's address is whatever somebody signed in to WebChat said it was, so it is dialled as
        // any address somebody chose. It answers nothing anybody reads.
        if (settings.WebPush.IsConfigured)
        {
            services.AddSingleton<IPushMessageSender>(sp => new ModernWebPushSender(
                new HttpClient(sp.GetRequiredService<PublicDialler>().CreateHandler())
                {
                    // AppNotifier's is each push's.
                    Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 64 * 1024
                },
                settings.WebPush.PublicKey!, settings.WebPush.PrivateKey!, settings.WebPush.Subject!));
        }

        // On the timer a background script tells somebody something, so it needs both somewhere to run and keys
        // to tell them with. Without either none runs, and what a page sends needs the keys alone.
        if (settings.Background.Runner.Length > 0 && settings.WebPush.IsConfigured)
        {
            services
                .AddSingleton<BackgroundErrors>()
                .AddSingleton<BackgroundRuns>()
                .AddHostedService<BackgroundPoller>();
        }

        // The check browser's one way out, where it has a proxy to go through (in the deployment its network
        // has no other): the public internet alone.
        if (settings.Checks.Browser.Proxy.Length > 0)
        {
            services.AddHostedService<CheckEgress>();
        }

        // Where every way a person's sessions end is announced, which ends their app sessions at once, the
        // store WebChat's devices are in, without which no app has notifications, and the deployment's metrics feed, where a broken app is a household error the operator sees (and a
        // failed tool call too, by the shared filter). Connected when first asked, so a host run or a test
        // without Redis connects to nothing and publishes nothing.
        if (settings.RedisConnectionString.Length > 0)
        {
            services
                .AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(settings.RedisConnectionString))
                .AddHostedService<EndedAppSessionsListener>()
                // WebChat's devices, where an app's notifications go as its own do.
                .AddSingleton<IPushSubscriptionStore, RedisPushSubscriptionStore>()
                .AddMetricsPublishing(AppErrorReports.ServiceName, settings.Metrics);
        }

        services
            .AddToolServer(settings, ToolResponse.Create)
            // A page waits on each ask's whole reply, and nobody there can approve a call.
            .AddAgentTurns()
            // An ask's images, kept for the app's household until the agent has fetched them for every turn
            // that may, then swept.
            .AddUploadStore(AskUploads.On(settings.StoragePath), settings.Retention)
            // Gate-on-live: an ask nobody is polling for is answered unavailable at once rather than
            // buffered for an agent that may never come.
            .AddChannelServer(DeliveryPolicy.GateOnLive)
            .WithTools<Asks.RegisterAgentsTool>()
            // The agent's calls of the tools an ask's own page carries out.
            .WithTools<CallPageToolTool>()
            .AddFileSystemTools<AppsFileSystem>()
            .AddFileSystemResource<AppsFileSystem>()
            // A deleted conversation's working copies go at the agent's word.
            .AddKeptConversations(sp => ActivatorUtilities.CreateInstance<KeptCopies>(sp))
            // How an app is built, checked and published, loaded on demand; offered only where /apps is.
            .AddSkills(AppsSkill.Text);

        return services;
    }
}