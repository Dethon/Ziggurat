using Agent.App;
using Agent.Settings;
using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Tunnel;
using Domain.Judgments;
using Domain.Monitor;
using Domain.Prompts;
using Domain.Security;
using Domain.Security.Signing;
using Domain.Skills;
using Domain.Tools.FileSystem;
using Infrastructure.Agents;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Agents.Mcp;
using Infrastructure.Clients;
using Infrastructure.Clients.Accounts;
using Infrastructure.Clients.Channels;
using Infrastructure.Clients.Documents;
using Infrastructure.Clients.Video;
using Infrastructure.Conversations;
using Infrastructure.Extensions;
using Infrastructure.HtmlProcessing;
using Infrastructure.Judgments;
using Infrastructure.Metrics;
using Infrastructure.StateManagers;
using Infrastructure.Tunnels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Agent.Modules;

public static class InjectorModule
{
    // What the settings say of calling a model, as the clients are built with it.
    public static OpenRouterConfig ModelConfigOf(AgentSettings settings) =>
        new()
        {
            ApiUrl = settings.OpenRouter.ApiUrl,
            ApiKey = settings.OpenRouter.ApiKey,
            MaxContextTokens = settings.OpenRouter.MaxContextTokens,
            CompactAtTokens = settings.OpenRouter.CompactAtTokens,
            AnswerTimeout = settings.OpenRouter.AnswerTimeout,
            SummaryAnswerTimeout = settings.OpenRouter.SummaryAnswerTimeout,
            ProviderRouting = settings.OpenRouter.ProviderRouting,
            PatchableModelIds = settings.PatchableModels.Select(m => m.Id).ToList(),
            ModelEfforts = settings.PatchableModels.Where(m => m.Efforts is { Count: > 0 })
                .ToDictionary(m => m.Id, m => m.Efforts!, StringComparer.OrdinalIgnoreCase),
            ModelCompactAtTokens = settings.PatchableModels.Where(m => m.CompactAtTokens is not null)
                .ToDictionary(m => m.Id, m => m.CompactAtTokens!.Value, StringComparer.OrdinalIgnoreCase),
            ModelContextTokens = settings.PatchableModels.Where(m => m.ContextTokens is not null)
                .ToDictionary(m => m.Id, m => m.ContextTokens!.Value, StringComparer.OrdinalIgnoreCase),
            MediaLimits = settings.Attachments.Limits,
            MaxInlineImageBytes = settings.ReadImages.MaxInlineBytes,
            SoundListening = settings.SoundListening,
            LemonadeAnswerTimeout = settings.LemonadeChat.AnswerTimeout
        };

    extension(IServiceCollection services)
    {
        public IServiceCollection AddAgent(AgentSettings settings)
        {
            // Before any of them is read: a section the settings lack is named here, not met as a
            // NullReferenceException wherever it is first used.
            RequiredSettings.Checked(settings);

            var llmConfig = ModelConfigOf(settings);

            // The agents are each household's (HouseholdAgents): what the deployment itself names is its
            // worker profiles, its shared servers and its channels, each checked here before anything is
            // registered. A template reaches only the shared servers among these (HouseholdAgents).
            var named = settings.SubAgents.SelectMany(a => a.McpServerEndpoints)
                .Concat(settings.SharedServers.All)
                .ToList();

            // An endpoint is a server's URL or a household server's name (reached through its tunnel),
            // and nothing else: anything else would slip past the credential check below and fail in
            // the first session that dialled it — or, for a channel, in a connection retrying for ever.
            var unreadable = named
                .Concat(settings.ChannelEndpoints.Select(c => c.Endpoint))
                .Where(endpoint => ServerAddress.FromUrl(endpoint) is null && !TunnelCredentialProtocol.IsServerName(endpoint))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (unreadable.Count > 0)
            {
                throw new InvalidOperationException(
                    $"MCP endpoints that are neither an http(s) URL nor a household server's name: {string.Join(", ", unreadable)}.");
            }

            // And for a server the deployment configured without its credential: dialled bare, its
            // gate would refuse every call, and the session that needed it would fail far from here.
            var credentials = McpCredentials.From(settings.Mcp);
            var uncredentialed = credentials.MissingFor(named.Concat(settings.ChannelEndpoints.Select(c => c.Endpoint)));
            if (uncredentialed.Count > 0)
            {
                throw new InvalidOperationException(
                    $"No MCP credential for {string.Join(", ", uncredentialed)}: set MCP__SECRETS__<host> for each " +
                    "configured server, the same value the server reads as MCP__SHAREDSECRET.");
            }

            // The same rule for the other thing an agent names rather than carries: a section id
            // nothing declares is a behaviour somebody meant to give an agent and it would
            // otherwise go missing in silence. The projection refuses it too, per agent built;
            // this refuses the deployment.
            PromptManifest.Validate(
                AgentTemplates.All.Select(a => (a.Id, (IEnumerable<string>)a.PromptSections))
                    .Concat(settings.SubAgents.Select(a => (a.Id, (IEnumerable<string>)a.PromptSections))));

            var lemonadeChatHost = new LemonadeChatHostOptions
            {
                ApiUrl = settings.LemonadeChat.ApiUrl,
                ApiKey = settings.LemonadeChat.ApiKey
            };

            return services
                .AddSingleton(settings.AgentDefaults)
                .AddSingleton(settings.Retention)
                // The credentials checked above, and the only ones: the agent factory applies them
                // to every configured endpoint it composes, and each channel connection presents
                // its own server's.
                .AddSingleton(credentials)
                // The agent's own key, opened before anything dials: a deployment generates it into
                // its volume on first start, and its public half is what every server verifies a call
                // token against (AgentKeysApi).
                .AddSingleton(_ => SigningKeyStore.Open(settings.Signing))
                // On the wall clock, which is what every server's gate checks a token's dates
                // against — not the TimeProvider registered below, which an eval pins to its
                // scenario's day for what the prompt says the date is.
                .AddSingleton(sp => new CallTokens(
                    sp.GetRequiredService<SigningKeyStore>(), TimeProvider.System, settings.CallTokens,
                    settings.Delegations))
                // A fire's delegation is the agent's own word, checked against its own keys — every
                // one it still publishes, so a rotation strands nothing before redelegate re-signs it —
                // on the wall clock it was signed on, and against the delivery default the servers
                // that raise fires resolve a deliverTo with (Domain/delivery.json).
                .AddSingleton(sp => new DelegationVerifier(
                    sp.GetRequiredService<SigningKeyStore>(), TimeProvider.System, settings.Delivery,
                    settings.Mcp.TokenVerification))
                // A check's reads (AppCallsApi): the call token this agent signed for the apps server,
                // handed back by it, checked against the same keys and wall clock.
                .AddSingleton(sp => new CheckCallVerifier(
                    sp.GetRequiredService<SigningKeyStore>(),
                    settings.SharedServers.Apps is { } apps ? ServerAddress.FromUrl(apps) : null,
                    TimeProvider.System, settings.Mcp.TokenVerification))
                .AddRedis(settings.Redis, settings.Retention)
                // A video or recording the model reads is made small in this container, with the ffmpeg its
                // image installs: its bytes reach no one but the store the send reads back.
                .AddSingleton(new FfmpegTools(
                    settings.VideoReading.Ffmpeg, settings.VideoReading.Ffprobe, settings.VideoReading.Threads))
                .AddSingleton(new ReadGate(settings.VideoReading.MaxConcurrent))
                .AddSingleton(sp =>
                {
                    var audio = new FfmpegAudioReader(
                        settings.AudioReading,
                        sp.GetRequiredService<FfmpegTools>(),
                        sp.GetRequiredService<ReadGate>(),
                        sp.GetRequiredService<ILogger<FfmpegAudioReader>>());
                    return new MediaReaders(
                        new FfmpegVideoReader(
                            settings.VideoReading,
                            new VideoWork(sp.GetRequiredService<FfmpegTools>(), sp.GetRequiredService<ILogger<VideoWork>>()),
                            sp.GetRequiredService<ReadGate>(),
                            sp.GetRequiredService<ILogger<FfmpegVideoReader>>(),
                            audio),
                        audio);
                })
                // A PDF the model reads is counted with the qpdf the image installs, and sent as it is.
                .AddSingleton<IDocumentReader>(sp => new QpdfDocumentReader(
                    settings.DocumentReading,
                    sp.GetRequiredService<ReadGate>(),
                    sp.GetRequiredService<ILogger<QpdfDocumentReader>>()))
                .AddSingleton<IVisualReader, VisualReader>()
                .AddMetricsPublishing("agent")
                .AddSingleton<ChatThreadResolver>()
                // One per host: the exec tool mints a call token on it for each sandbox command and
                // the bridge endpoint answers that command's file operations from it.
                .AddSingleton<IVfsBridge>(sp => new VfsBridge(sp.GetRequiredService<TimeProvider>(), settings.VfsBridge))
                .AddSingleton<IDomainToolRegistry, DomainToolRegistry>()
                // Before the channel connections start, so a restarted agent has its people's
                // custom agents back by the first turn; a plain IHostedService singleton, so the
                // one instance the provider reads is the one that loads.
                .AddSingleton<ICustomAgentStore>(sp => new RedisCustomAgentStore(
                    sp.GetRequiredService<IConnectionMultiplexer>()))
                .AddSingleton(sp => new CustomAgentRegistry(sp.GetRequiredService<ICustomAgentStore>()))
                .AddSingleton<IHostedService>(sp => sp.GetRequiredService<CustomAgentRegistry>())
                // Each household's agents, from its configuration: read with the agent's own credential
                // there (CALLERS__agent, the one it holds for its own API) and a token it signs for
                // the configuration, so that credential alone, which SexyTime's server shares, opens
                // no household's key.
                // The signing key is opened at the first ask, not as the reader is made: the host
                // resolves its hosted services before anything is asked.
                .AddHouseholdConfiguration(
                    settings.Accounts, settings.AgentApi.SharedSecret,
                    sp => () => HouseholdConfigurationClient.AgentToken(sp.GetRequiredService<CallTokens>())())
                .AddSingleton(settings.SharedServers)
                .AddSingleton<IHouseholdAgentSource>(sp => new HouseholdAgentSource(
                    sp.GetRequiredService<IHouseholdConfiguration>(),
                    settings.SharedServers,
                    sp.GetService<ILogger<HouseholdAgentSource>>()))
                .AddSingleton<IAgentDefinitionProvider, AgentDefinitionProvider>()
                // Who of a household an owner disabled, from the same view the turn's agents are built
                // from: the monitor refuses their turns and believes no delegation naming them.
                .AddSingleton<IAccountStanding>(sp => new HouseholdAccountStanding(sp.GetRequiredService<IHouseholdConfiguration>()))
                // Read once the agent listens, and waited for by the channel connections, so their
                // first registration carries the home's agents rather than none.
                .AddSingleton(sp => new ChannelAgentCatalogs(
                    sp.GetRequiredService<IHouseholdAgentSource>(),
                    settings.Accounts.ConfigurationLifetime,
                    sp.GetRequiredService<ILogger<ChannelAgentCatalogs>>(),
                    sp.GetService<IHostApplicationLifetime>()?.ApplicationStarted ?? default))
                .AddSingleton<IHostedService>(sp => sp.GetRequiredService<ChannelAgentCatalogs>())
                // One for every agent and for memory, so a plan at its limit is left alone by them all.
                .AddSingleton(sp => new ChatGptPlanSessions(
                    sp.GetRequiredService<IChatGptPlanTokens>(), settings.ChatGptPlan, TimeProvider.System,
                    sp.GetService<ILogger<ChatGptPlanSessions>>()))
                .AddSingleton<IAgentFactory>(sp =>
                    new MultiAgentFactory(
                        sp,
                        sp.GetRequiredService<IAgentDefinitionProvider>(),
                        llmConfig,
                        sp.GetRequiredService<IDomainToolRegistry>(),
                        sp.GetRequiredService<IMetricsPublisher>(),
                        sp.GetService<ILoggerFactory>()))
                .AddSingleton(sp => (IPromptPrimer)sp.GetRequiredService<IAgentFactory>())
                // A household agent's mounts read outside any conversation (a built app's reads), over
                // what its turns are built from. Optional parts as the factory's: a host with no relay
                // reaches no household server, and one with no call tokens signs nothing.
                .AddSingleton(sp => new ViewerRegistries(
                    sp.GetRequiredService<IAgentDefinitionProvider>(),
                    sp.GetRequiredService<McpCredentials>(),
                    sp.GetRequiredService<TimeProvider>(),
                    sp.GetService<IOwnServers>(),
                    sp.GetService<CallTokens>(),
                    sp.GetService<ILoggerFactory>()))
                // A built app's reads, through those registries, kept per reader while they are used and at
                // the exec bridge's per-file ceiling (AppCallsApi).
                .AddAppCalls(settings.VfsBridge, settings.AppCalls)
                // Shares the chat clients' connection pool, which is the whole point: a
                // keep-alive against its own pool would warm a connection no turn ever uses.
                // Registered as a plain IHostedService singleton, not through AddHostedService:
                // that one dedups by implementation type, so a second keep-alive of this class
                // would be silently dropped. Jev is asked on this connection too.
                .AddSingleton<IHostedService, HostedConnectionKeepAlive>(sp => new HostedConnectionKeepAlive(
                    new HttpClient(HostedConnectionPool.Shared, disposeHandler: false),
                    new HostedConnectionKeepAliveOptions
                    {
                        BaseAddress = settings.OpenRouter.ApiUrl,
                        ApiKey = settings.OpenRouter.ApiKey
                    },
                    sp.GetRequiredService<IMetricsPublisher>(),
                    TimeProvider.System,
                    sp.GetRequiredService<ILogger<HostedConnectionKeepAlive>>()))
                // Shares the chat clients' pool for the same reason the keep-alive does.
                .AddSingleton(sp => new OpenRouterModelCapabilities(
                    new HttpClient(HostedConnectionPool.Shared, disposeHandler: false)
                    {
                        BaseAddress = new Uri(settings.OpenRouter.ApiUrl)
                    },
                    sp.GetRequiredService<ILogger<OpenRouterModelCapabilities>>()))
                .AddSingleton<IModelCapabilityCatalog>(sp =>
                    sp.GetRequiredService<OpenRouterModelCapabilities>())
                .AddHostedService<ModelCapabilityRefresher>()
                .AddLemonadeChatHost(lemonadeChatHost)
                .AddTypeSafe(settings.TypeSafe.KeyedBy(settings.OpenRouter.ApiKey), settings.SkillPreload, settings.ExecScreen);
        }

        // The judge is registered as every Jev host registers it; the preloader and the exec screen
        // are this host's uses. With no key the judge answers absence, so the screen still runs:
        // every sandbox exec runs and every outpost exec is asked, which is the no-verdict rule.
        private IServiceCollection AddTypeSafe(
            TypeSafeOptions typeSafe, SkillPreloadSettings skillPreload, ExecScreenSettings execScreen) =>
            services
                .AddTypeSafeJudge(typeSafe, keepConnectionAlive: false)
                .AddSingleton<ISkillsOffered, Infrastructure.Agents.Skills.SkillsOfferedMemory>()
                .AddSingleton<ISkillPreloader>(sp => new SkillPreloader(
                    sp.GetRequiredService<IJudge>(),
                    skillPreload,
                    sp.GetRequiredService<TimeProvider>(),
                    sp.GetRequiredService<IMetricsPublisher>()))
                .AddSingleton<IExecScreen>(sp => new ExecScreen(
                    sp.GetRequiredService<IJudge>(),
                    execScreen,
                    sp.GetRequiredService<TimeProvider>(),
                    sp.GetRequiredService<IMetricsPublisher>()));

        // The deployment's box is the home's: an empty address is none, and its source answers nothing;
        // a configured one is asked for its models on a timer. Every household's own box is read from
        // its configuration and asked on the same timer (HouseholdLemonadeHosts), whether or not the
        // deployment has a box of its own.
        private IServiceCollection AddLemonadeChatHost(LemonadeChatHostOptions host)
        {
            if (host.IsConfigured)
            {
                services
                    .AddSingleton(host)
                    // Shares the chat clients' pool: the pool is per host, so the box gets its own
                    // connections inside it, and the discovery rides the same ones the turns use.
                    .AddSingleton(sp => new LemonadeModelDiscovery(
                        new HttpClient(HostedConnectionPool.Shared, disposeHandler: false),
                        host,
                        sp.GetRequiredService<ILogger<LemonadeModelDiscovery>>()))
                    .AddSingleton<ILemonadeModelSource>(sp => sp.GetRequiredService<LemonadeModelDiscovery>());
            }
            else
            {
                services.AddSingleton<ILemonadeModelSource>(FixedLemonadeModelSource.None);
            }

            return services
                .AddSingleton(sp => new HouseholdLemonadeHosts(
                    host, sp.GetRequiredService<ILemonadeModelSource>(), sp.GetRequiredService<IHouseholdConfiguration>(),
                    sp.GetRequiredService<ILoggerFactory>(),
                    // A box behind a household's router, through its own forwarder's tunnel: the relay
                    // is in the serving process alone, so a command's host reaches none.
                    sp.GetService<TunnelRegistry>() is { } tunnels
                        ? household => tunnels.StreamsTo(household, HouseholdServerNames.Lemonade, TunnelProtocol.ChatTag)
                        : null))
                .AddSingleton<ILemonadeHosts>(sp => sp.GetRequiredService<HouseholdLemonadeHosts>())
                // Read once the agent listens, as the channel catalogues are.
                .AddHostedService(sp => new LemonadeModelRefresher(
                    sp.GetRequiredService<HouseholdLemonadeHosts>(),
                    sp.GetRequiredService<ILogger<LemonadeModelRefresher>>(),
                    sp.GetService<LemonadeModelDiscovery>(),
                    sp.GetService<IHostApplicationLifetime>()?.ApplicationStarted ?? default))
                // Each household's own box is a dashboard tile of that household's, probed from what
                // its Keys page saved, on the pool its turns ride (or its kit's tunnel).
                .AddHostedService(sp => new LemonadeBoxHealthProbes(
                    () => sp.GetRequiredService<HouseholdLemonadeHosts>().Boxes,
                    sp.GetRequiredService<IMetricsPublisher>(),
                    HostedConnectionPool.Shared));
        }

        public IServiceCollection AddChatMonitoring(AgentSettings settings, CommandLineParams cmdParams)
        {
            // A channel server's /mcp is gated like every other deployment server's, so each run of a
            // connection — and every reconnect it makes — presents that server's credential, which the
            // host hands it with the endpoint (a household server's tunnel presents its own). The
            // channels dialled by URL each have one connection serving every household, made here; a
            // household server named by its server name has one per household, made by the host as
            // that household first opens its tunnel.
            foreach (var endpoint in settings.ChannelEndpoints.Where(e => !NamesOwnServer(e)))
            {
                services = services.AddSingleton<IChannelConnection>(sp => ConnectionFor(sp, settings, endpoint, ChannelHousehold.Every));
            }

            return services
                .AddSingleton(sp => new LiveConnectionSet<IChannelConnection>(sp.GetServices<IChannelConnection>()))
                .AddSingleton<IConnectionSet<IChannelConnection>>(sp =>
                    sp.GetRequiredService<LiveConnectionSet<IChannelConnection>>())
                .AddSingleton<AgentFireCounter>()
                .AddSingleton<IAttachmentSource>(sp => new ChannelAttachmentSource(
                    sp.GetRequiredService<IConnectionSet<IChannelConnection>>(),
                    sp.GetService<ILogger<ChannelAttachmentSource>>()))
                .AddSingleton<ChatMonitor>()
                .AddSingleton<LostTurns>()
                .AddHostedService<LostTurnsKeeping>()
                .AddHostedService<ChatMonitoring>()
                .AddHostedService(sp =>
                    new ChannelConnectionHost(
                        settings.ChannelEndpoints,
                        sp.GetServices<IChannelConnection>().OfType<IMcpChannelConnection>().ToList(),
                        // The channels dialled by URL serve every household and are told the home's
                        // agents; a household's own channel server is told its household's.
                        () => CatalogOf(sp, settings, null, home: true),
                        sp.GetRequiredService<ILogger<ChannelConnectionHost>>(),
                        sp.GetService<IHostApplicationLifetime>()?.ApplicationStarted ?? default,
                        sp.GetRequiredService<McpCredentials>(),
                        // A channel endpoint naming a household server follows that server's tunnels
                        // (the relay's, AddTunnelRelay).
                        sp.GetService<IOwnChannelServers>(),
                        sp.GetRequiredService<ChannelAgentCatalogs>().FirstRead,
                        async (household, ct) =>
                        {
                            await sp.GetRequiredService<ChannelAgentCatalogs>().ReadAsync(household.HouseholdId, ct);
                            return () => CatalogOf(sp, settings, household.HouseholdId, household.Home);
                        },
                        (endpoint, household) =>
                        {
                            var connection = ConnectionFor(sp, settings, endpoint, household);
                            sp.GetRequiredService<LiveConnectionSet<IChannelConnection>>().Add(connection);
                            return connection;
                        }));
        }

        // Read per registration, not captured once: attachment capability is discovered from the model
        // provider and refreshed while the agent runs.
        // A household's own channel server offers its own box's models; a channel the deployment dials
        // is the home's, on the home's box, and is told every household's own beside it.
        private static IReadOnlyList<AgentCatalogEntry> CatalogOf(
            IServiceProvider sp, AgentSettings settings, string? householdId, bool home) =>
            AgentCatalogBuilder.Build(
                sp.GetRequiredService<ChannelAgentCatalogs>().Current(householdId),
                settings.PatchableModels,
                sp.GetRequiredService<IModelCapabilityCatalog>(),
                sp.GetRequiredService<ILemonadeHosts>().For(householdId, home)?.Models ?? FixedLemonadeModelSource.None);

        private static IReadOnlyDictionary<string, IReadOnlyList<PatchableModel>> HouseholdLemonadeModels(IServiceProvider sp) =>
            sp.GetRequiredService<ILemonadeHosts>().ModelsByHousehold
                .ToDictionary(h => h.Key, h => LemonadeModelCatalog.ToPatchable(h.Value));

        private static bool NamesOwnServer(ChannelEndpoint endpoint) =>
            McpServerEndpoint.Of(endpoint.Endpoint, _ => null).NamesOwnServer;

        private static McpChannelConnection ConnectionFor(
            IServiceProvider sp, AgentSettings settings, ChannelEndpoint endpoint, ChannelHousehold household) =>
            new(endpoint.ChannelId, endpoint.AttachOnly, sp.GetService<ILogger<McpChannelConnection>>(),
                callTokens: sp.GetRequiredService<CallTokens>())
            {
                HostsReviewCopies = endpoint.HostsReviewCopies,
                ShowsReasoning = endpoint.ShowsReasoning,
                ShowsToolCalls = endpoint.ShowsToolCalls,
                ShowsToolResults = endpoint.ShowsToolResults ?? endpoint.ShowsToolCalls,
                Household = household,
                ConversationGone = sp.GetService<KeptConversationSweeper>() is { } sweeper ? sweeper.SaidGone : null,
                HouseholdLemonadeModels = household.IsEvery ? () => HouseholdLemonadeModels(sp) : null,
                DeploymentPays = !string.IsNullOrWhiteSpace(settings.OpenRouter.ApiKey)
            };

        private IServiceCollection AddRedis(RedisConfiguration config, RetentionSettings retention)
        {
            return services
                .AddSingleton(TimeProvider.System)
                .AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(config.ConnectionString))
                .AddSingleton(sp => new RedisThreadStateStore(
                    sp.GetRequiredService<IConnectionMultiplexer>(),
                    retention,
                    sp.GetRequiredService<TimeProvider>()))
                .AddSingleton<IThreadStateStore>(sp => sp.GetRequiredService<RedisThreadStateStore>())
                // A conversation's summary and what its requests cost are keys its history owns, so the one
                // store keeps all three.
                .AddSingleton<IConversationCompactions>(sp => sp.GetRequiredService<RedisThreadStateStore>())
                .AddSingleton<IConversationUsages>(sp => sp.GetRequiredService<RedisThreadStateStore>())
                .AddSingleton<ITurnJournal>(sp => sp.GetRequiredService<RedisThreadStateStore>())
                .AddSingleton<IApprovalWaivers>(sp => new RedisApprovalWaivers(
                    sp.GetRequiredService<IConnectionMultiplexer>(), retention))
                // The topics the agent mints itself: a voice conversation's (TopicMintingApi), and a
                // fire's that only an attach-only channel delivers, which nothing else anchors.
                .AddSingleton<IConversationFactory>(sp => new ConversationFactory(
                    sp.GetRequiredService<IThreadStateStore>(), sp.GetRequiredService<TimeProvider>()))
                .AddSingleton<IPushSubscriptionStore>(sp => new RedisPushSubscriptionStore(
                    sp.GetRequiredService<IConnectionMultiplexer>()))
                // Outside this process: recycling the agent must not blind it to a picture that is
                // still in view.
                .AddSingleton<IReadImageStore>(sp => new RedisReadImageStore(
                    sp.GetRequiredService<IConnectionMultiplexer>()));
        }
    }
}