using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.Extensions;
using Domain.Prompts;
using Domain.Skills;
using Domain.Tools.Ask;
using Domain.Tools.FileSystem;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Agents.Mcp;
using Infrastructure.Metrics;
using Infrastructure.StateManagers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Agents;

public sealed class MultiAgentFactory(
    // Nullable, truthfully: the sub-agent tests build the factory without a container, and every
    // service resolved from it is optional for that path — the one exception is the thread state
    // store, which only a history-keeping spec reaches and which refuses by name below.
    IServiceProvider? serviceProvider,
    IAgentDefinitionProvider definitionProvider,
    OpenRouterConfig openRouterConfig,
    IDomainToolRegistry domainToolRegistry,
    IMetricsPublisher? metricsPublisher = null,
    ILoggerFactory? loggerFactory = null) : IAgentFactory
{
    private readonly McpPromptCache _promptCache = new(TimeProvider.System, TimeSpan.FromSeconds(60));

    private readonly ILogger? _logger = loggerFactory?.CreateLogger<MultiAgentFactory>();

    // Which Lemonade box each household's turns run on: its own, the deployment's for the home, or none.
    // A host that reads no household's boxes (a test, the eval) has the deployment's for the home alone.
    private readonly ILemonadeHosts _lemonadeHosts =
        serviceProvider?.GetService<ILemonadeHosts>()
        ?? new DeploymentLemonadeHost(serviceProvider?.GetService<LemonadeChatHostOptions>(), LemonadeModelsOf(serviceProvider));

    // The credential each configured endpoint presents, by its host, read once for every agent and
    // worker this factory builds. Absent in a host that registered none, which presents nothing and
    // whose gates refuse, so the gate rather than this decides what an unset credential means.
    private readonly McpCredentials _credentials =
        serviceProvider?.GetService<McpCredentials>() ?? McpCredentials.From(null);

    // The models a patch may name for a household: the configured ones it can pay for, then whatever its
    // box has at the moment of asking. A household with no box patches to the configured models alone.
    private PatchableModelWhitelist Whitelist(LemonadeHost? lemonade, ModelPayer payer) =>
        new(openRouterConfig.PatchableModelIds ?? [], lemonade?.Models ?? FixedLemonadeModelSource.None, AccessOf(payer));

    // Absent in a host that borrows no plan's tokens (a test, the eval), which no plan then pays.
    private readonly ChatGptPlanSessions? _plans = serviceProvider?.GetService<ChatGptPlanSessions>();

    private ModelAccess AccessOf(ModelPayer payer) => new(OpenRouterPays(payer.Key), _plans is null ? null : payer.Plan);

    // On the household's key, or the deployment's where a payer names none; its .env may leave that empty.
    private bool OpenRouterPays(ModelKey? key) => key is not null || !string.IsNullOrWhiteSpace(openRouterConfig.ApiKey);

    private static ILemonadeModelSource LemonadeModelsOf(IServiceProvider? serviceProvider) =>
        serviceProvider?.GetService<ILemonadeModelSource>() ?? FixedLemonadeModelSource.None;

    public async Task<DisposableAgent> CreateAsync(
        AgentKey agentKey, string userId, string? agentId, IToolApprovalHandler approvalHandler, Account? account = null,
        string? tenantId = null, CancellationToken ct = default, string? channelId = null,
        bool asksItsPerson = true)
    {
        // The household the turn is for runs its own agents (a turn acting for nobody runs the home's).
        // A person's custom agents are registered under their account — household and person — so a
        // turn finds them by the account it acts for, never by its sender, which may be the account's
        // display name or anything a channel reports. A turn acting for no account sees the
        // household's agents alone.
        var householdId = tenantId ?? account?.TenantId;
        var household = await definitionProvider.ForHouseholdAsync(householdId, ct);
        // Before anything is built, so a household that cannot pay is asked nothing: not its agents'
        // servers, and no model.
        // A household paid with the deployment's key (the home) cannot pay either when the deployment's
        // .env left that key empty and it has no ChatGPT plan: refused the same way, which the person is
        // told, rather than thrown out of the turn's setup, which answers them nothing.
        var payer = household.Payer ?? throw new HouseholdWithoutKeyException(household.HouseholdId ?? householdId ?? "");
        var access = AccessOf(payer);
        if (access is { OpenRouter: false, Plan: null })
        {
            throw new HouseholdWithoutKeyException(household.HouseholdId ?? householdId ?? "");
        }

        var agents = await definitionProvider.GetAllAsync(householdId, account, ct);

        // By id or not at all. Falling back to the first configured agent read routing off the
        // order of a display catalogue, so a request that named nobody was answered by whichever
        // assistant happened to be listed first. Who answers a message that names no agent is
        // decided before the message is grouped (AgentDefaults, then the household's default).
        var definition = string.IsNullOrEmpty(agentId)
            ? null
            : agents.FirstOrDefault(a => a.Id == agentId);

        _ = definition ?? throw new AgentNotFoundException(agentId, household.HouseholdId ?? householdId);
        // The channel's own sections beside the ones it selects: whoever serves a satellite answers aloud.
        definition = definition with
        {
            PromptSections = [.. definition.PromptSections.Union(PromptManifest.ForChannel(channelId), StringComparer.OrdinalIgnoreCase)],
            // Its own, or where the household cannot pay for that another it can, as its picker shows it.
            Model = access.InPlaceOf(definition.Model, openRouterConfig.PatchableModelIds ?? [])
                    ?? throw new HouseholdWithoutKeyException(household.HouseholdId ?? householdId ?? "")
        };

        var deployment = DeploymentEndpoints.Of(household);
        var lemonade = _lemonadeHosts.For(household.HouseholdId ?? householdId, home: household.Configuration is null or { IsHome: true });
        var spec = AgentSpecProjection.ForAgent(
            definition, agentKey, userId, openRouterConfig, Whitelist(lemonade, payer), lemonade?.Options.Address,
            _credentials, deployment, _logger, householdId, household) with
        { Lemonade = lemonade };

        return Build(spec, approvalHandler, household.AsBuilt(definition.Id), asksItsPerson);
    }

    public DisposableAgent CreateSubAgent(
        SubAgentDefinition definition,
        IToolApprovalHandler approvalHandler,
        SpawnContext spawn) =>
        CreateSubAgent(definition, approvalHandler, spawn, _lemonadeHosts.For(spawn.TenantId, home: spawn.TenantId is null));

    // A worker runs on its parent's household's box, as on its parent's key.
    private DisposableAgent CreateSubAgent(
        SubAgentDefinition definition, IToolApprovalHandler approvalHandler, SpawnContext spawn, LemonadeHost? lemonade)
    {
        var spec = AgentSpecProjection.ForSubAgent(
            definition, spawn, openRouterConfig, Whitelist(lemonade, new ModelPayer(spawn.TenantId, spawn.Key, spawn.Plan)), lemonade?.Options.Address, _credentials, _logger)
            with
        { Lemonade = lemonade };

        return Build(spec, approvalHandler);
    }

    // Everything that differs between an agent and a subagent was resolved by the projection,
    // so nothing here asks which one it is building.
    private DisposableAgent Build(
        AgentSpec spec, IToolApprovalHandler approvalHandler, AgentAsBuilt? builtFrom = null, bool asksItsPerson = false)
    {
        IMetricsPublisher agentPublisher = metricsPublisher is not null
            ? new AgentMetricsPublisher(metricsPublisher, spec.AgentId, spec.MetricsAgentName, spec.TenantId)
            : NoOpMetricsPublisher.Instance;

        var chatClient = CreateChatClient(
            spec.Model, agentPublisher, spec.MaxContextTokens,
            sessionId: spec.RoutingSessionId,
            providerRouting: spec.ProviderRouting,
            key: spec.Key,
            keyHousehold: spec.TenantId,
            // The turn's [Current time: …] stamp is in the household's zone, the prompt's day's: a
            // stamp in the host's zone beside a prompt in the household's gives the model two clocks.
            turnZone: TimeZones.Named(spec.TimeZone),
            lemonade: spec.Lemonade,
            plan: spec.Plan,
            history: spec.OwnHistory);

        // Composed from the spec this build is already running against, so the parent's values
        // reach the projection with no second source of truth for any of them.
        // The spawner is absent in every deployment, so the factory builds its own workers; when
        // one is registered it stands in for them whole, which is the only way a scenario about
        // the parent's decision can avoid paying for a worker's answer.
        var spawner = serviceProvider?.GetService<ISubAgentSpawner>();

        // A worker's run is kept where its parent's history is, and only there: a host with no store
        // (a harness) runs each worker once, as every host did before runs were kept. A stand-in keeps
        // none either, so its answer names no run that nothing could continue.
        var keepsRuns = spec.KeepsHistory && spawner is null
                        && serviceProvider?.GetService<IThreadStateStore>() is not null;
        var spawn = new SpawnContext(
            spec.ConversationId, spec.UserId, spec.WhitelistPatterns, spec.UsesOutposts,
            spec.Model, spec.ProviderRouting, spec.TenantId, spec.WithheldServers, spec.TimeZone, spec.Key,
            [.. spec.McpServerEndpoints.Select(e => e.Address)],
            spec.MaxToolRounds,
            Plan: spec.Plan);

        var featureConfig = new FeatureConfig(
            SubAgentFactory: (def, run) => spawner is null
                ? CreateSubAgent(def, approvalHandler, spawn with { Run = run }, spec.Lemonade)
                : spawner.Spawn(def),
            UserId: spec.UserId,
            ConversationContextProvider: () => ConversationContextMeta.Current,
            RunsKeptUnder: keepsRuns ? new AgentKey(spec.ConversationId, spec.AgentId) : null);

        // An agent a person talks to may ask them a question of its own, whatever its features. A worker
        // may not: built by no household's configuration, it answers the agent that spawned it.
        var domainTools = domainToolRegistry
            .GetToolsForFeatures(spec.EnabledFeatures, featureConfig)
            .Concat(asksItsPerson ? [AskPersonTool.Create()] : [])
            .ToList();
        var domainPrompts = domainToolRegistry
            .GetPromptsForFeatures(spec.EnabledFeatures)
            .ToList();

        var stateStore = spec.KeepsHistory
            ? (serviceProvider ?? throw new InvalidOperationException(
                    "A history-keeping agent needs a service provider to resolve its thread state "
                    + "store, and this factory was built without one."))
                .GetRequiredService<IThreadStateStore>()
            : new NullThreadStateStore();

        var effectiveClient = new ToolApprovalChatClient(
            chatClient, approvalHandler, spec.ConversationId, spec.WhitelistPatterns, agentPublisher,
            // Absent in every deployment: only an evaluation harness registers one, and what it
            // watches has to be the agent the deployment builds rather than one assembled beside it.
            serviceProvider?.GetService<IToolInvocationObserver>(),
            // Optional as the preloader is: a host with no screen runs an unasked exec as it did
            // before the screen existed. A worker gets it by this same line, screened on its
            // delegation prompt.
            serviceProvider?.GetService<IExecScreen>(),
            spec.AgentId,
            spec.Payer,
            spec.MaxToolRounds);

        return new McpAgent(
            spec,
            effectiveClient,
            stateStore,
            agentPublisher,
            // The deployment registers the system clock; an evaluation harness registers the
            // instant its scenario is pinned to, so the prompt's date agrees with the turn's.
            serviceProvider?.GetService<TimeProvider>() ?? TimeProvider.System,
            domainTools,
            domainPrompts,
            loggerFactory,
            _promptCache,
            // Optional: a host with no outposts — every test host but the outposts' own — simply
            // has none to offer, which is the same answer as an agent that did not opt in.
            serviceProvider?.GetService<IOutposts>(),
            BuildReadImageSupport(spec, agentPublisher),
            // Optional for the same reason: a host with no judge preloads nothing and the model
            // loads for itself. A worker gets it by this same line, judged on its delegation
            // prompt, so a delegated task also starts on the task.
            serviceProvider?.GetService<ISkillPreloader>(),
            // Optional as well: a host with no bridge endpoint runs sandbox commands with only the
            // sandbox's own disk, as before the bridge existed.
            serviceProvider?.GetService<IVfsBridge>(),
            // The agent's call tokens, which every server's gate asks a tool call for. The
            // deployment registers them; a host that does not sends calls every gated server
            // refuses, which is the loud failure an unsigned deployment should be. A worker gets
            // them by this same line, and signs for its parent's person because it carries its
            // parent's context.
            serviceProvider?.GetService<CallTokens>(),
            // Where a household's own server is reached: its tunnel in the deployment, the server a
            // stack hosts in process in a test. A host with neither reaches none, and a session that
            // needs one fails as a configured endpoint that will not answer does.
            serviceProvider?.GetService<IOwnServers>(),
            // Which own servers the turn's household set up is asked at each turn's start, of the
            // same view the agent was built from: a worker asks its parent's household by this same
            // line, so it reaches no server its parent's household never set up.
            ct => definitionProvider.ForHouseholdAsync(spec.TenantId, ct),
            // A conversation asks before each later turn whether its household still defines the
            // agent so, and builds it again if not; a worker is never asked.
            builtFrom);
    }

    // Everything file_read needs to show the model a picture, resolved where the spec and the
    // container are both in reach. Each per-turn part stays a delegate: the tool set is built once
    // per session, and both the tool call being answered and the model the turn resolved to change
    // underneath it.
    internal ReadImageSupport BuildReadImageSupport(AgentSpec spec, IMetricsPublisher publisher)
    {
        // The plan that pays, asked per call: it may be paused for a while, and OpenRouter answers meanwhile.
        var plan = ChatGptPlanPayment.Of(spec.Payer, _plans, OpenRouterPays(spec.Key));
        string model() => FunctionInvokingChatClient.CurrentContext?.Options?.ModelId ?? spec.Model;
        bool byPlan() => plan?.Takes(model()) == true;

        return new ReadImageSupport
        {
            // Optional exactly as the attachment source is: a host with no state store keeps reading
            // text and answers honestly that it cannot show an image.
            Store = serviceProvider?.GetService<IReadImageStore>(),
            CurrentCallId = () => FunctionInvokingChatClient.CurrentContext?.CallContent.CallId,
            // The id the send will look the bytes up under: hydration reads it off the turn's own
            // options, so the write reads it off the same turn rather than off the spec — a run
            // that carries no context (a harness, a benchmark) then refuses instead of storing
            // bytes under a key no send will ever ask for.
            CurrentConversationId = () => ConversationContextMeta.Current?.ConversationId,
            ModelAcceptsImages = () => Accepts(model(), AttachmentKind.Image, spec.Lemonade),
            MaxBytes = () => openRouterConfig.MaxInlineImageBytesFor(model()),
            Videos = serviceProvider?.GetService<MediaReaders>()?.Video,
            ModelAcceptsVideo = () =>
                !byPlan() && TakesSoundAndVideo(model(), spec.Payer) && Accepts(model(), AttachmentKind.Video, spec.Lemonade),
            Audio = serviceProvider?.GetService<MediaReaders>()?.Audio,
            ModelAcceptsAudio = () => !byPlan() && AcceptsAudio(model(), spec.Payer),
            // A turn on the household's own box sends nothing of it anywhere else, as no judgment is asked for one.
            Listener = () => !LemonadeModelId.IsLemonade(model()) && WritesSoundDown(spec.Key)
                ? new SoundListener(
                    openRouterConfig.SoundListening, () => CreateListeningClient(spec, publisher),
                    loggerFactory?.CreateLogger<SoundListener>())
                : null,
            Documents = serviceProvider?.GetService<IDocumentReader>(),
            ModelAcceptsDocuments = () => Accepts(model(), AttachmentKind.Document, spec.Lemonade)
        };
    }

    // Wherever there is a key, an owner's who keeps OpenRouter from answering for OpenAI's models included: it
    // stands in for no plan, which takes no sound (user's decision, 2026-12-24).
    private bool WritesSoundDown(ModelKey? key) =>
        openRouterConfig.SoundListening is { Model.Length: > 0 } && OpenRouterPays(key);

    // OpenRouter alone, whatever pays for the turn: a plan takes no sound. Its request is billed to the turn's
    // person and counted with the conversation, and is no round of it.
    private IChatClient CreateListeningClient(AgentSpec spec, IMetricsPublisher publisher) => ReportingARefusedKey(
        new OpenRouterChatClient(
            openRouterConfig.ApiUrl,
            spec.Key?.Reveal() ?? openRouterConfig.ApiKey,
            openRouterConfig.SoundListening.Model,
            metricsPublisher: ConversationContextMeta.Current is { } turn
                ? new TurnMetricsPublisher(publisher, turn, AppAsking())
                : publisher,
            providerRouting: openRouterConfig.ProviderRouting,
            transportHandler: serviceProvider?.GetService<ModelTransport>()?.Handler,
            counted: CountOf(spec.OwnHistory) is { } counted ? counted with { OwnRounds = false } : null,
            logger: loggerFactory?.CreateLogger<OpenRouterChatClient>()),
        spec.Key, spec.TenantId);

    // The built app whose ask the tool call in flight is part of, which its turn's own message says.
    private static string? AppAsking() =>
        FunctionInvokingChatClient.CurrentContext?.Messages.LastOrDefault(m => m.Role == ChatRole.User)?.GetAppTurn()?.AppId;

    private ConversationCount? CountOf(string? history) =>
        history is not null && serviceProvider?.GetService<IConversationUsages>() is { } usages
            ? ConversationCount.Of(usages, history)
            : null;

    // Audio is no attachment kind, so it is asked on its own; a Lemonade model is sent none, since its
    // client speaks no audio part.
    private bool AcceptsAudio(string model, ModelPayer payer) =>
        !LemonadeModelId.IsLemonade(model)
        && TakesSoundAndVideo(model, payer)
        && (serviceProvider?.GetService<IModelCapabilityCatalog>() is not { } catalog || catalog.AcceptsAudio(model));

    // A ChatGPT plan takes neither, so a hosted model is sent them only where OpenRouter can be.
    private bool TakesSoundAndVideo(string model, ModelPayer payer) =>
        LemonadeModelId.IsLemonade(model) || AccessOf(payer).OpenRouterServes(model);

    // Permissive wherever the catalogue is silent, the same rule AttachmentCapability states: model
    // capability is discovered from the provider, and a lookup that has not answered yet must not
    // remove the feature from everyone. A Lemonade model is answered by the box that has it.
    private bool Accepts(string model, AttachmentKind kind, LemonadeHost? lemonade)
    {
        if (LemonadeModelId.IsLemonade(model))
        {
            return LemonadeModelOf(model, lemonade)?.AcceptedAttachmentKinds.Contains(kind) ?? true;
        }

        return serviceProvider?.GetService<IModelCapabilityCatalog>() is not { } catalog
               || catalog.GetAcceptedAttachmentKinds(model).Contains(kind);
    }

    // The smaller of the agent's window and the one the box loaded the model with; a model whose
    // window the box did not report fits the agent's, as an OpenRouter turn does.
    private static int? LemonadeWindow(string model, int? agentWindow, LemonadeHost? lemonade) =>
        (agentWindow, LemonadeModelOf(model, lemonade)?.ContextWindow) switch
        {
            ({ } agent, { } discovered) => Math.Min(agent, discovered),
            (var agent, null) => agent,
            (null, var discovered) => discovered
        };

    private static LemonadeModel? LemonadeModelOf(string model, LemonadeHost? lemonade) =>
        (lemonade?.Models.Current ?? []).FirstOrDefault(m =>
            string.Equals(LemonadeModelId.Namespaced(m.Id), model, StringComparison.OrdinalIgnoreCase));

    // The OpenRouter client is built exactly as before. With a Lemonade box for the turn's household it
    // is one side of a routing client, the other being a client for that box; without one it is the
    // whole client, and no turn can reach a Lemonade model because none is ever whitelisted.
    // It is sent with the household's own key, or the deployment's where none is given (the home's
    // agents and anything built for nobody); the box is the household's own, or the deployment's for
    // the home, on its own key.
    internal IChatClient CreateChatClient(
        string model, IMetricsPublisher? publisher = null, int? maxContextTokens = null,
        string? sessionId = null, ProviderRouting? providerRouting = null,
        HttpMessageHandler? transportHandler = null, HttpMessageHandler? lemonadeTransportHandler = null,
        ModelKey? key = null, string? keyHousehold = null, TimeZoneInfo? turnZone = null, LemonadeHost? lemonade = null,
        ChatGptPlan? plan = null, string? history = null)
    {
        var effectivePublisher = publisher ?? metricsPublisher;
        var effectiveContext = maxContextTokens ?? openRouterConfig.MaxContextTokens;
        // Optional in both senses: a host with no channel connections registers none, and a
        // client built without a container has no way to ask. Neither is an error — the turn
        // simply reaches the model with no bytes put back.
        var attachmentSource = serviceProvider?.GetService<IAttachmentSource>();
        // The other half of the same pass: the tool writes the bytes here and this send reads
        // them back, so both ends have to be handed the one store or neither works. The
        // capability lookups ride along, because the send must not put an image or a video part
        // in front of a patched model that cannot take it — the wire rejects the whole request.
        var readImageStore = serviceProvider?.GetService<IReadImageStore>();

        var payer = new ModelPayer(keyHousehold, key, plan);
        var payment = ChatGptPlanPayment.Of(payer, _plans, OpenRouterPays(key));

        // A box's requests are its conversation's as OpenRouter's are.
        var counted = CountOf(history);

        IChatClient openRouter = new OpenRouterChatClient(
            openRouterConfig.ApiUrl,
            key?.Reveal() ?? openRouterConfig.ApiKey,
            model,
            effectiveContext,
            effectivePublisher,
            sessionId,
            providerRouting: providerRouting,
            transportHandler: transportHandler ?? serviceProvider?.GetService<ModelTransport>()?.Handler,
            attachmentSource: attachmentSource,
            mediaLimits: openRouterConfig.MediaLimits,
            readImageStore: readImageStore,
            modelAcceptsImages: m => Accepts(m, AttachmentKind.Image, lemonade),
            modelAcceptsVideo: m => TakesSoundAndVideo(m, payer) && Accepts(m, AttachmentKind.Video, lemonade),
            turnZone: turnZone,
            modelAcceptsDocuments: m => Accepts(m, AttachmentKind.Document, lemonade),
            modelAcceptsAudio: m => AcceptsAudio(m, payer),
            chatGptPlan: payment,
            modelOwnEfforts: m => openRouterConfig.ModelEfforts?.GetValueOrDefault(m) ?? [],
            summaries: history is { } own && serviceProvider?.GetService<IConversationCompactions>() is { } kept
                ? new ConversationSummaries(kept, own, openRouterConfig.CompactAtTokensFor)
                {
                    AnswerWithin = openRouterConfig.SummaryAnswerTimeout
                }
                : null,
            counted: counted,
            logger: loggerFactory?.CreateLogger<OpenRouterChatClient>(),
            soundWrittenDown: WritesSoundDown(key));

        openRouter = ReportingARefusedKey(openRouter, key, keyHousehold);

        if (lemonade?.Options is not { IsConfigured: true } host)
        {
            return openRouter;
        }

        var onTheBox = new LemonadeChatClient(
            host,
            effectivePublisher,
            sessionId,
            transportHandler: lemonade.Transport ?? lemonadeTransportHandler,
            attachmentSource: attachmentSource,
            mediaLimits: openRouterConfig.MediaLimits,
            readImageStore: readImageStore,
            modelAcceptsImages: m => Accepts(m, AttachmentKind.Image, lemonade),
            contextWindowFor: model => LemonadeWindow(model, effectiveContext, lemonade),
            modelAcceptsVideo: m => Accepts(m, AttachmentKind.Video, lemonade),
            turnZone: turnZone,
            modelAcceptsDocuments: m => Accepts(m, AttachmentKind.Document, lemonade),
            answerWithin: openRouterConfig.LemonadeAnswerTimeout,
            counted: counted);

        return new HostRoutingChatClient(openRouter, onTheBox);
    }

    // A household's own key that OpenRouter refuses is the owner's to fix, so their keys page is told; the
    // deployment's key is the operator's, and the box has a key of its own.
    private IChatClient ReportingARefusedKey(IChatClient openRouter, ModelKey? key, string? household) =>
        key is not null && household is not null && serviceProvider?.GetService<IHouseholdKeyReports>() is { } reports
            ? new RefusedKeyReportingChatClient(
                openRouter, household, reports, loggerFactory?.CreateLogger<RefusedKeyReportingChatClient>())
            : openRouter;
}

public record OpenRouterConfig
{
    public required string ApiUrl { get; init; }
    public required string ApiKey { get; init; }
    public int? MaxContextTokens { get; init; }

    // The size at which a turn's conversation is summarised (OpenRouterChatClient), or none, and the
    // models summarised at another of their own (PatchableModel.CompactAtTokens), by id.
    public int? CompactAtTokens { get; init; }
    public IReadOnlyDictionary<string, int>? ModelCompactAtTokens { get; init; }
    public int? CompactAtTokensFor(string model) =>
        ModelCompactAtTokens is { } own && own.TryGetValue(model, out var size) ? size : CompactAtTokens;

    // How long a hosted model may go without saying anything of a summary (ConversationSummaries.AnswerWithin).
    public TimeSpan SummaryAnswerTimeout { get; init; } = ConversationSummaries.DefaultAnswerWithin;

    public ProviderRouting? ProviderRouting { get; init; }
    public IReadOnlyList<string>? PatchableModelIds { get; init; }

    // The reasoning efforts a configured model takes beside the ones every model is offered
    // (PatchableModel.Efforts), by its id.
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? ModelEfforts { get; init; }
    public MediaLimits MediaLimits { get; init; } = MediaLimits.Default;
    public long MaxInlineImageBytes { get; init; } = ReadImageSupport.DefaultMaxBytes;

    // Refused at the read rather than named on the next send, where the model's vendor takes less.
    public long MaxInlineImageBytesFor(string model) => Math.Min(MaxInlineImageBytes, MediaLimits.For(model).OnePictureBytes);

    // Who writes a sound down for a turn whose model is not played it.
    public SoundListeningSettings SoundListening { get; init; } = new();

    // How long a Lemonade box may go without saying anything: a hosted model's wait for a turn stays the SDK's.
    public TimeSpan LemonadeAnswerTimeout { get; init; } = LemonadeChatClient.DefaultAnswerWithin;
}