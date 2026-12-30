using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Contracts;
using Domain.Conversations;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics.Enums;
using Domain.Extensions;
using Domain.Metrics;
using Domain.Prompts;
using Domain.Skills;
using Domain.Tools.FileSystem;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Agents.Mcp;
using Infrastructure.Agents.Skills;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Agents;

public sealed class McpAgent : DisposableAgent
{
    private readonly string _description;
    private readonly IReadOnlyList<AIFunction> _domainTools;
    private readonly string _agentId;
    private readonly SessionReach _reach;
    private readonly bool _noTools;
    private readonly IReadOnlySet<string> _withheldTools;
    private readonly Func<CancellationToken, Task<HouseholdAgents>>? _household;

    // What the household defined this agent as when it was built; null for one it does not define.
    private readonly AgentAsBuilt? _builtFrom;
    private readonly ModelPayer _payer;
    private readonly IReadOnlySet<string> _filesystemEnabledTools;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly ILogger<McpAgent>? _logger;
    private readonly ChatClientAgent _innerAgent;
    private readonly string _name;
    private readonly AgentInstructions _instructions;
    private readonly TurnConfigResolver _turnConfigs;
    private readonly TurnOptions _turnOptions;
    private readonly string? _promptsPerson;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly IMetricsPublisher _metricsPublisher;
    private readonly string _model;
    private readonly string _conversationId;
    private readonly McpPromptCache? _promptCache;
    private readonly ReadImageSupport? _readImages;
    private readonly IVfsBridge? _bridge;
    private readonly CallTokens? _callTokens;

    private readonly IChatClient _chatClient;
    private readonly SkillsProvider _skills;
    private readonly RedisChatMessageStore _history;
    private readonly ConcurrentDictionary<AgentSession, ReconciledSession> _threadSessions = [];
    private int _isDisposed;

    public override string? Name => _innerAgent.Name;
    public override string? Description => _innerAgent.Description;

    // A session and the household servers it was built with, which the next turn's start compares
    // with what it finds.
    private sealed record ReconciledSession(ThreadSession Session, ServerReach Reach);

    // The spec carries every configured value, so nothing about what this agent is can be
    // expressed by omitting an argument. What is left are the live collaborators, and the
    // metrics publisher is one of them and required: handing the agent no publisher is what
    // silently cost every subagent its turn latency.
    public McpAgent(
        AgentSpec spec,
        IChatClient chatClient,
        IThreadStateStore stateStore,
        IMetricsPublisher metricsPublisher,
        TimeProvider timeProvider,
        IReadOnlyList<AIFunction> domainTools,
        IReadOnlyList<PromptSection> domainPrompts,
        ILoggerFactory? loggerFactory = null,
        McpPromptCache? promptCache = null,
        IOutposts? outposts = null,
        ReadImageSupport? readImages = null,
        ISkillPreloader? skillPreloader = null,
        IVfsBridge? bridge = null,
        CallTokens? callTokens = null,
        IOwnServers? ownServers = null,
        Func<CancellationToken, Task<HouseholdAgents>>? household = null,
        AgentAsBuilt? builtFrom = null,
        TurnsUnderWay? turns = null)
    {
        _reach = new SessionReach(
            spec.McpServerEndpoints, spec.TenantId, spec.WithheldServers, household, ownServers, outposts, spec.UsesOutposts);
        _payer = spec.Payer;
        _household = household;
        _builtFrom = builtFrom;
        _noTools = spec.NoTools;
        _withheldTools = spec.WithheldTools;
        _filesystemEnabledTools = spec.FilesystemEnabledTools;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory?.CreateLogger<McpAgent>();
        _name = spec.DisplayName;
        _instructions = new AgentInstructions(spec, domainPrompts, timeProvider, _logger);
        _turnConfigs = new TurnConfigResolver(spec, _logger);
        _turnOptions = new TurnOptions(spec.DisplayName, _logger);
        _description = spec.Description;
        _promptsPerson = spec.NamesItsPerson ? spec.UserId : null;
        _domainTools = domainTools;
        _agentId = spec.AgentId;
        _metricsPublisher = metricsPublisher;
        _model = spec.Model;
        _conversationId = spec.ConversationId;
        _promptCache = promptCache;
        _readImages = readImages;
        _bridge = bridge;
        _callTokens = callTokens;
        _history = new RedisChatMessageStore(
            stateStore, metricsPublisher, spec.ConversationId, _loggerFactory?.CreateLogger<RedisChatMessageStore>(),
            timeProvider, turns, spec.MainChat?.ToString());
        _skills = new SkillsProvider(
            SkillsOf, skillPreloader, _history.LastProvided, RegistryOf, spec.Payer, spec.AgentId, _history.Added);
        _chatClient = chatClient;
        _innerAgent = chatClient.AsAIAgent(new ChatClientAgentOptions
        {
            Name = spec.DisplayName,
            Description = spec.Description,
            ChatHistoryProvider = _history,
            // The skills are the session's — they arrive with the servers it dialled — so the
            // provider asks for them by session, on each turn, and offers nothing to a session
            // whose servers ship none.
            AIContextProviders = [_skills]
        });
    }

    private IReadOnlyList<PromptSkill> SkillsOf(AgentSession? thread) =>
        thread is not null && _threadSessions.TryGetValue(thread, out var session) ? session.Session.Skills : [];

    private IVirtualFileSystemRegistry? RegistryOf(AgentSession? thread) =>
        thread is not null ? GetFileSystemRegistry(thread) : null;

    public override IReadOnlyList<PromptSkill> GetSkills(AgentSession thread) => SkillsOf(thread);

    public override ModelPayer Payer => _payer;

    public override Task<IReadOnlyList<ChatMessage>> GetHistoryAsync(AgentSession thread, CancellationToken ct) =>
        _history.ReadAsync(thread);

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) == 1)
        {
            return;
        }

        await _syncLock.WithLockAsync(async () =>
        {
            foreach (var session in _threadSessions.Values)
            {
                await session.Session.DisposeAsync();
            }

            _threadSessions.Clear();
        });
        _skills.Dispose();
        _syncLock.Dispose();
        _chatClient.Dispose();
    }

    protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_isDisposed == 1, this);
        return _innerAgent.CreateSessionAsync(cancellationToken);
    }

    public override async Task WarmupSessionAsync(AgentSession thread, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_isDisposed == 1, this);
        // Pre-create the ThreadSession (MCP connections + tool discovery) so this
        // cost overlaps with first-message handling. The _syncLock in
        // GetOrCreateSessionAsync makes the subsequent RunStreaming reuse it.
        using var latency = _metricsPublisher.MeasureLatency(LatencyStage.SessionWarmup, _conversationId);
        await PersonasSessionAsync(thread, ct);
    }

    // The least any provider takes: OpenAI's refuse a request for fewer.
    private const int FewestOutputTokens = 16;

    // Sends what a turn on `channelId` would, but for what somebody says in it, and lets the answer go: what
    // is wanted is the provider having read the prompt. Down the turn's own path from the instructions on,
    // so the two requests begin alike whatever comes to be added to them.
    public async Task PrimeAsync(string channelId, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_isDisposed == 1, this);
        var thread = await CreateSessionAsync(ct);
        var reconciled = await PersonasSessionAsync(thread, ct);

        var context = new ConversationContext(
            _agentId, _conversationId, ServiceSenders.PromptPrime, new ReplyTarget(channelId, null));
        var message = new ChatMessage(ChatRole.User, "(Nobody has spoken yet.)");
        message.SetSenderId(ServiceSenders.PromptPrime);
        message.SetAgentId(_agentId);
        message.SetConversationContext(context);
        // Already judged, or the preloader would ask which skill this needs.
        SkillPreloadPending.Attach(message, Task.FromResult(SkillPreload.NotAsked));

        var turnConfig = _turnConfigs.Resolve([message], null);
        var options = _turnOptions.Build(
            Surface(reconciled, turnConfig, page: null), context, turnConfig, steering: null, mocked: null, saysBeside: _ => { });
        options.ChatOptions!.MaxOutputTokens = FewestOutputTokens;
        options.ChatOptions.AdditionalProperties![ToolApprovalChatClient.RunsNoCallsKey] = true;

        await foreach (var _ in _innerAgent.RunStreamingAsync([message], thread, options, ct))
        {
        }
    }

    // Only what the session already built. Nothing is created here: a caller asking before the
    // session exists is asking about an agent that has not warmed up, and the answer is "no
    // filesystem yet" rather than a session built as a side effect of the question.
    public override IVirtualFileSystemRegistry? GetFileSystemRegistry(AgentSession thread) =>
        _threadSessions.TryGetValue(thread, out var session) ? session.Session.FileSystemRegistry : null;

    public override async ValueTask DisposeThreadSessionAsync(AgentSession thread)
    {
        ObjectDisposedException.ThrowIf(_isDisposed == 1, this);
        await _syncLock.WithLockAsync(async () =>
        {
            if (_threadSessions.Remove(thread, out var session))
            {
                await session.Session.DisposeAsync();
            }
        });
    }

    protected override async ValueTask<JsonElement> SerializeSessionCoreAsync(
        AgentSession session,
        JsonSerializerOptions? jsonSerializerOptions = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_isDisposed == 1, this);
        return await _innerAgent.SerializeSessionAsync(session, jsonSerializerOptions, cancellationToken);
    }

    protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(
        JsonElement serializedThread,
        JsonSerializerOptions? jsonSerializerOptions = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_isDisposed == 1, this);

        // ChatClientAgentSession expects { "stateBag": { "ChatHistoryProviderState": "..." }, "conversationId": ... }
        if (serializedThread.TryGetProperty("stateBag", StringComparison.InvariantCultureIgnoreCase, out _))
        {
            return _innerAgent.DeserializeSessionAsync(serializedThread, jsonSerializerOptions, cancellationToken);
        }

        // Legacy format: plain AgentKey string or other value — wrap into stateBag
        var json = new JsonObject
        {
            ["stateBag"] = new JsonObject
            {
                [RedisChatMessageStore.StateKey] = serializedThread.ToJsonNode()
            }
        };
        serializedThread = JsonSerializer.Deserialize<JsonElement>(json.ToJsonString());
        return _innerAgent.DeserializeSessionAsync(serializedThread, jsonSerializerOptions, cancellationToken);
    }

    protected override async Task<AgentResponse> RunCoreAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? thread = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_isDisposed == 1, this);
        var response = RunCoreStreamingAsync(messages, thread, options, cancellationToken);
        return (await response.ToArrayAsync(cancellationToken)).ToAgentResponse();
    }

    protected override IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
        IEnumerable<ChatMessage> messages,
        AgentSession? thread = null,
        AgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var messageList = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        return RunTurnAsync(messageList, thread, options, cancellationToken);
    }

    // An iterator, so that nothing below runs until the stream is enumerated — resolving the patch
    // included. A Lemonade model the host does not offer throws out of that resolution, and the
    // conversation group folds a throw into an error reply only while enumerating: raised at call
    // time it is a turn that failed to set up, which ends the group and answers nothing. The base
    // RunStreamingAsync happens to defer as well, but that is the library's shape, not a contract
    // this agent leans on.
    private async IAsyncEnumerable<AgentResponseUpdate> RunTurnAsync(
        IReadOnlyList<ChatMessage> messageList,
        AgentSession? thread,
        AgentRunOptions? options,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_isDisposed == 1, this);
        var session = thread ?? await CreateSessionAsync(ct);

        // What this turn's workers do is said in its reply while the call that runs them is still out,
        // and that its conversation is being summarised while the request that will read the summary waits.
        // Kept as the reply passes, all of it from the first thing that can fail, and what is said beside it is
        // read in after: that is no part of the reply, and kept, the model would read a worker's steps as its own.
        var beside = new BesideReply();
        var reply = beside.Read(
            read => _history.Keeping(
                session, messageList, ReplyAsync(messageList, session, options, beside, read),
                (options as TurnRunOptions)?.Steering, read),
            ct);
        await foreach (var update in reply.WithCancellation(ct))
        {
            yield return update;
        }
    }

    private async IAsyncEnumerable<AgentResponseUpdate> ReplyAsync(
        IReadOnlyList<ChatMessage> messageList,
        AgentSession thread,
        AgentRunOptions? options,
        BesideReply beside,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var turnConfig = _turnConfigs.Resolve(messageList, options);
        var effectiveModel = turnConfig.ModelOverride ?? _model;

        // The model this turn runs on, as resolved: the history store keeps it on every reply message,
        // so a reroll on another model is told apart from the reply beside it. On each of the turn's
        // own messages (steers that went in together are several), with the effort beside it where
        // that goes by name: what a later request reads to tell where persistent mode began and
        // ended (PersistentTurnNote).
        foreach (var asked in messageList.Where(m => m.Role == ChatRole.User))
        {
            asked.SetModel(effectiveModel);
            asked.SetExactEffort(turnConfig.Effort?.OpenRouterName);
        }
        var source = RunInSessionAsync(messageList, thread, options, turnConfig, beside, ct);

        using var total = _metricsPublisher.MeasureLatency(
            LatencyStage.LlmTotal, _conversationId, model: effectiveModel);
        // The first token is a point inside the total span, not a span of its own, so its scope is
        // disposed on the first update rather than by a using. A stream that yields nothing never
        // disposes it and publishes no first-token latency, which is what the old firstEmitted flag
        // did too — there is no such thing as the first token of an empty stream.
        var firstToken = _metricsPublisher.MeasureLatency(
            LatencyStage.LlmFirstToken, _conversationId, model: effectiveModel);
        await foreach (var update in source.WithCancellation(ct))
        {
            firstToken.Dispose();
            yield return update;
        }
    }

    private async IAsyncEnumerable<AgentResponseUpdate> RunInSessionAsync(
        IReadOnlyList<ChatMessage> messageList,
        AgentSession thread,
        AgentRunOptions? options,
        TurnConfig turnConfig,
        BesideReply beside,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var reconciled = turnConfig.App is { } app
            ? await AppSessionAsync(thread, app, cancellationToken)
            : await PersonasSessionAsync(thread, cancellationToken);

        // Said on the turn's own message, never in the instructions: the system prompt is the cached
        // prefix every turn shares, and which of a household's machines are on is this turn's news.
        // Stamped as data and rendered by the decoration, so the persisted message stays as typed.
        var turnsMessage = messageList.LastOrDefault(m => m.Role == ChatRole.User);
        turnsMessage?.SetOfflineServers(reconciled?.Reach.OwnServers.Offline ?? []);

        // Of the message the turn's config is resolved from (TurnConfigResolver), so a worker is told the model
        // the turn runs on: steers that went in together may each name one.
        var conversationContext = turnsMessage?.GetConversationContext();

        var steering = (options as TurnRunOptions)?.Steering;
        var mocked = (options as TurnRunOptions)?.MockedWrites;
        options = TurnConfigResolver.AreTheAgentsToBuild(options)
            ? _turnOptions.Build(Surface(reconciled, turnConfig, (options as TurnRunOptions)?.Page), conversationContext, turnConfig, steering, mocked, beside.Say)
            : options;

        await foreach (var update in _innerAgent.RunStreamingAsync(messageList, thread, options, cancellationToken))
        {
            yield return update;
        }
    }

    // What the turn is told and may call. An app's ask calls what its declared servers offer, the file
    // tools over their mounts alone, and nothing that is no server's (workers, memory); declaring none of
    // the agent's servers, it calls nothing of the agent's. Either way it calls what its own page offers.
    private TurnSurface Surface(ReconciledSession? reconciled, TurnConfig turnConfig, PageToolCaller? page) =>
        (turnConfig.App, reconciled) switch
        {
            ({ } app, null) => new TurnSurface([.. OfferedBy(app, page)], _instructions.ForApp(app, null), MountsItsConversation: false),
            ({ } app, { Session: var session }) => new TurnSurface(
                [.. session.Tools, .. OfferedBy(app, page)], _instructions.ForApp(app, session), session.MountsItsConversation),
            (null, { Session: var session }) =>
                new TurnSurface([.. session.Tools], _instructions.ForPersona(session), session.MountsItsConversation),
            _ => throw new InvalidOperationException("A turn that is no app's ask runs in a session.")
        };

    private static IEnumerable<AITool> OfferedBy(AppTurn app, PageToolCaller? page) =>
        page is null ? [] : app.Tools.Select(tool => new PageToolFunction(tool, page));

    // Asked by the conversation before each later turn, of the same view the agent was built from,
    // which the reader keeps a moment and drops when the accounts service announces a save. One the household no
    // longer has is stale too: building it again is what refuses the turn and says why. A view
    // that cannot be read just now keeps the agent as it is: the turn's standing was asked of the same
    // view a moment before, so this is a blip, and a turn is not refused over it.
    public override async ValueTask<bool> IsStaleAsync(CancellationToken ct)
    {
        if (_household is null || _builtFrom is null)
        {
            return false;
        }

        try
        {
            return (await _household(ct)).AsBuilt(_agentId) != _builtFrom;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "Agent '{AgentName}' could not ask its household whether it changed; it runs as built", _name);
            return false;
        }
    }

    // A built app's ask runs in a session of the agent's servers it declared alone, reconciled as any turn's,
    // so a later ask of the same conversation declaring other servers builds its own. One declaring none of
    // them runs in none, and lets go of the one an earlier ask left, whose skills and mounts are read off
    // the thread.
    private async Task<ReconciledSession?> AppSessionAsync(AgentSession thread, AppTurn app, CancellationToken ct)
    {
        if (_reach.NarrowedTo(app.Servers) is { } declared)
        {
            return await GetOrCreateSessionAsync(thread, declared, [], conversation: null, ct);
        }

        await DisposeThreadSessionAsync(thread);
        return null;
    }

    // The session the agent's own turns run in, which can look back into its conversation (ConversationFileSystem).
    private Task<ReconciledSession> PersonasSessionAsync(AgentSession thread, CancellationToken ct) =>
        GetOrCreateSessionAsync(
            thread, _reach, _domainTools,
            new ConversationFileSystem(() => _history.ReadSoFarAsync(thread), _instructions.Zone), ct);

    // Reconciled at every turn's start. The household's servers and (for an agent opted in) its
    // machines are asked again — a lookup, not a dial — and a session built with the very servers
    // found now is the one this turn runs in. One that came online since, went offline, or
    // reconnected as a new generation of its tunnel makes
    // this turn build a new session in its place, so a server joins or leaves between turns and a
    // session's tools never change under it (ADR 0012). Turns of one conversation group run one at a
    // time, so the session replaced has no call in flight.
    private async Task<ReconciledSession> GetOrCreateSessionAsync(
        AgentSession thread, SessionReach sessionReach, IReadOnlyList<AIFunction> domainTools,
        ConversationFileSystem? conversation, CancellationToken ct)
    {
        return await _syncLock.WithLockAsync(async () =>
        {
            var reach = await sessionReach.ResolveAsync(ct);
            if (_threadSessions.TryGetValue(thread, out var existing))
            {
                if (existing.Reach.ReachesTheSameAs(reach))
                {
                    return existing;
                }

                _logger?.LogInformation(
                    "Agent '{AgentName}' rebuilds its session: its household's servers or machines changed since "
                    + "the last turn (offline now: {Offline}; machines now: {Outposts})",
                    _name,
                    reach.OwnServers.Offline.Count == 0 ? "none" : string.Join(", ", reach.OwnServers.Offline),
                    reach.Composed.Outposts.Count == 0 ? "none" : string.Join(", ", reach.Composed.Outposts.Select(o => o.Name)));
                _threadSessions.TryRemove(thread, out _);
                await existing.Session.DisposeAsync();
            }

            var (newSession, reached) = await SessionReach.BuildAsync(reach, new SessionShape(
                _name, _promptsPerson, _description, domainTools, _filesystemEnabledTools, _loggerFactory,
                _promptCache, _readImages, _bridge, _noTools, _withheldTools, _callTokens,
                // A write's bare time is read in the household's zone, as the server that keeps the
                // schedule reads it, so the delegation describes the same instant the server will
                // fire at.
                _instructions.Zone, conversation), ct);

            var reconciled = new ReconciledSession(newSession, reached);
            _threadSessions[thread] = reconciled;
            return reconciled;
        }, ct);
    }
}