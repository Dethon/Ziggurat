using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.Metrics.Enums;
using Domain.Extensions;
using Domain.Metrics;
using Domain.Prompts;
using Domain.Skills;
using Domain.Tools.FileSystem;
using Domain.Tools.SubAgents;
using Infrastructure.Agents.ChatClients;
using Infrastructure.Agents.Mcp;
using Infrastructure.Agents.Skills;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Agents;

public sealed class McpAgent : DisposableAgent
{
    private readonly string? _customInstructions;
    private readonly string? _timeZone;
    private readonly string? _language;
    private readonly string _description;
    private readonly IReadOnlyList<AIFunction> _domainTools;
    private readonly IReadOnlyList<PromptSection> _domainPrompts;
    private readonly IReadOnlyList<PromptSection> _selectedSections;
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
    private readonly string _promptName;
    private readonly string _userId;
    private readonly ReasoningLevel? _reasoningEffort;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly TimeProvider _timeProvider;
    private readonly IMetricsPublisher _metricsPublisher;
    private readonly string _model;
    private readonly IPatchableModelSource _patchableModels;
    private readonly string? _lemonadeHostAddress;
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
    private string? _reportedPromptWarnings;

    public override string? Name => _innerAgent.Name;
    public override string? Description => _innerAgent.Description;

    // A session and the household servers it was built with, which the next turn's start compares
    // with what it finds.
    private sealed record ReconciledSession(ThreadSession Session, ServerReach Reach);

    // Both halves of a per-message config patch, and the response format the message asked for,
    // resolved once for a turn. The values ride that turn's ChatOptions, so nothing per-request
    // lives on the shared chat client and the model stamped on metrics is by construction the
    // model the request ran on.
    private sealed record TurnConfig(
        string? ModelOverride, ReasoningLevel? Effort, ResponseFormat? ResponseFormat = null, AppTurn? App = null);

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
        AgentAsBuilt? builtFrom = null)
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
        _promptName = spec.PromptName;
        _description = spec.Description;
        _userId = spec.UserId;
        _customInstructions = spec.CustomInstructions;
        _timeZone = spec.TimeZone;
        _language = spec.Language;
        _domainTools = domainTools;
        _domainPrompts = domainPrompts;
        _selectedSections = spec.PromptSections;
        _agentId = spec.AgentId;
        _reasoningEffort = ReasoningLevel.Parse(spec.ReasoningEffort);
        _timeProvider = timeProvider;
        _metricsPublisher = metricsPublisher;
        _model = spec.Model;
        _patchableModels = spec.PatchableModels;
        _lemonadeHostAddress = spec.LemonadeHostAddress;
        _conversationId = spec.ConversationId;
        _promptCache = promptCache;
        _readImages = readImages;
        _bridge = bridge;
        _callTokens = callTokens;
        _history = new RedisChatMessageStore(
            stateStore, metricsPublisher, spec.ConversationId, _loggerFactory?.CreateLogger<RedisChatMessageStore>());
        _skills = new SkillsProvider(SkillsOf, skillPreloader, _history.LastProvided, RegistryOf, spec.Payer, spec.AgentId);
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

    public override Task KeepUnansweredAsync(
        AgentSession thread, IReadOnlyList<ChatMessage> messages, string? failedWith, CancellationToken ct) =>
        _history.KeepUnansweredAsync(thread, messages, failedWith);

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
        await GetOrCreateSessionAsync(thread, _reach, _domainTools, ct);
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
        var turnConfig = ResolveTurnConfig(messageList, options);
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
        var source = RunCoreStreamingInnerAsync(messageList, thread, options, turnConfig, ct);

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

    private async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingInnerAsync(
        IReadOnlyList<ChatMessage> messageList,
        AgentSession? thread,
        AgentRunOptions? options,
        TurnConfig turnConfig,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_isDisposed == 1, this);
        thread ??= await CreateSessionAsync(cancellationToken);
        var reconciled = turnConfig.App is { } app
            ? await AppSessionAsync(thread, app, cancellationToken)
            : await GetOrCreateSessionAsync(thread, _reach, _domainTools, cancellationToken);

        // Said on the turn's own message, never in the instructions: the system prompt is the cached
        // prefix every turn shares, and which of a household's machines are on is this turn's news.
        // Stamped as data and rendered by the decoration, so the persisted message stays as typed.
        messageList.LastOrDefault(m => m.Role == ChatRole.User)
            ?.SetOfflineServers(reconciled?.Reach.OwnServers.Offline ?? []);

        var conversationContext = messageList
            .Select(m => m.GetConversationContext())
            .FirstOrDefault(c => c is not null);

        var steering = (options as TurnRunOptions)?.Steering;
        var mocked = (options as TurnRunOptions)?.MockedWrites;
        // What this turn's workers do is said in its reply while the call that runs them is still out,
        // and that its conversation is being summarised while the request that will read the summary waits.
        var beside = new BesideReply();
        options = AreTheAgentsToBuild(options)
            ? CreateRunOptions(Surface(reconciled, turnConfig), conversationContext, turnConfig, steering, mocked, beside.Say)
            : options;

        // What the reply streams goes to the history as it passes, so a reply the person stops is kept
        // as far as it got — unless the channel handed the turn's message back as it stopped it.
        _history.BeginCollecting(thread, steering);
        var reply = beside.Read(
            ct => _innerAgent.RunStreamingAsync(messageList, thread, options, ct), cancellationToken);
        await foreach (var update in reply.WithCancellation(cancellationToken))
        {
            // What is said beside this reply is no part of it: kept, the model would read a worker's
            // steps as its own.
            if (!BesideReply.IsBeside(update))
            {
                _history.Collect(thread, update);
            }

            yield return update;
        }
    }

    // None, or the group's, which carry what the turn needs beside the options rather than in their
    // place: the agent builds its own either way. Anything else is a caller's replacing them.
    private static bool AreTheAgentsToBuild(AgentRunOptions? options) => options is null or TurnRunOptions;

    // One resolution site for the whole patch, and one rejection rule for both fields: fall
    // back to the configured value and warn. A bad override never costs the user a turn, but
    // it never disappears silently either.
    private TurnConfig ResolveTurnConfig(IReadOnlyList<ChatMessage> messages, AgentRunOptions? suppliedOptions)
    {
        // A caller-supplied option set replaces everything CreateRunOptions would have built:
        // instructions, tools, reasoning effort and the config patch. Non-channel callers
        // (harnesses, benchmarks) legitimately do this, so it stays possible — but an agent
        // running stripped of what makes it that agent must not look like a normal turn.
        if (!AreTheAgentsToBuild(suppliedOptions))
        {
            _logger?.LogWarning(
                "Agent '{AgentName}' ran with caller-supplied AgentRunOptions; this turn uses none of " +
                "its instructions, tools, reasoning effort or config patch",
                _name);
            return new TurnConfig(
                (suppliedOptions as ChatClientAgentRunOptions)?.ChatOptions?.ModelId, null);
        }

        // The turn's own message only, never the history: a format asked for once is that turn's,
        // and the persisted message that still carries it must not shape the next answer. A worker
        // never inherits it: the format is the parent turn's contract with its channel, not a worker's.
        var userMessage = messages.LastOrDefault(m => m.Role == ChatRole.User);
        var patch = userMessage?.GetConfigPatch();

        return new TurnConfig(
            ResolveModelOverride(patch?.Model),
            ResolveEffort(patch?.ReasoningEffort),
            userMessage?.GetResponseFormat(),
            userMessage?.GetAppTurn());
    }

    private string? ResolveModelOverride(string? patchedModel)
    {
        if (string.IsNullOrWhiteSpace(patchedModel) ||
            string.Equals(patchedModel, _model, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Return the whitelist's own casing, not the patch's: OpenRouter model IDs are lowercase
        // slugs, and stamping the patch's casing verbatim can turn a valid override into a
        // model-not-found error.
        var resolved = _patchableModels.Ids
            .FirstOrDefault(id => string.Equals(id, patchedModel, StringComparison.OrdinalIgnoreCase));

        if (resolved is null)
        {
            // A Lemonade model the host does not offer is the one rejection that fails the turn.
            // Falling back would answer with a hosted provider a turn the person addressed to
            // their own machine, and say so only in a log line nobody reads. Discovery fails
            // closed, so this is most of what an outage of the box now costs. The Lemonade case
            // alone throws: a rejected hosted id, and a rejected effort below, keep the
            // warn-and-continue, because widening it turns every drifted client into failed turns.
            if (LemonadeModelId.IsLemonade(patchedModel))
            {
                // With no host for this household — none configured, or a box that is another
                // household's — no Lemonade model was offered, so the only way here is a client that
                // outlived the configuration. Say that, rather than naming an address it may not use.
                throw _lemonadeHostAddress is { } address
                    ? new LemonadeChatHostException(
                        address, $"it does not offer the model '{LemonadeModelId.Bare(patchedModel)}'")
                    : LemonadeChatHostException.NoHost(LemonadeModelId.Bare(patchedModel));
            }

            LogRejectedPatch("model", patchedModel, _model);
        }

        return resolved;
    }

    private ReasoningLevel? ResolveEffort(string? patchedEffort)
    {
        if (string.IsNullOrWhiteSpace(patchedEffort))
        {
            return _reasoningEffort;
        }

        var parsed = ReasoningLevel.TryParse(patchedEffort);
        if (parsed is null)
        {
            LogRejectedPatch("reasoningEffort", patchedEffort, _reasoningEffort?.ToString());
        }

        return parsed ?? _reasoningEffort;
    }

    // A client whose whitelist has drifted from the agent's shows up here: the rejected value
    // in the log is the evidence.
    private void LogRejectedPatch(string field, string value, string? fallback)
    {
        _logger?.LogWarning(
            "Rejected config patch {Field}={Value}; using {Fallback}", field, value, fallback ?? "unset");
    }

    // What the turn is told and may call. An app's ask calls what its declared servers offer, the file
    // tools over their mounts alone, and nothing that is no server's (workers, memory); declaring none of
    // the agent's servers, it calls nothing.
    private (IList<AITool> Tools, string Instructions) Surface(ReconciledSession? reconciled, TurnConfig turnConfig) =>
        (turnConfig.App, reconciled) switch
        {
            ({ } app, null) => (new List<AITool>(), BuildAppInstructions(app, null)),
            ({ } app, { Session: var session }) => ([.. session.Tools], BuildAppInstructions(app, session)),
            (null, { Session: var session }) => ([.. session.Tools], BuildInstructions(session)),
            _ => throw new InvalidOperationException("A turn that is no app's ask runs in a session.")
        };

    private ChatClientAgentRunOptions CreateRunOptions(
        (IList<AITool> Tools, string Instructions) surface, ConversationContext? conversationContext, TurnConfig turnConfig,
        TurnSteering? steering, MockedWrites? mocked, Action<AgentResponseUpdate> saysBeside)
    {
        return new ChatClientAgentRunOptions(new ChatOptions
        {
            ModelId = turnConfig.ModelOverride,
            Tools = surface.Tools,
            Instructions = surface.Instructions,
            // The summary is asked for because an OpenAI model on the Responses wire returns its
            // reasoning encrypted and empty without one; providers OpenRouter translates stream
            // theirs regardless, so this is what makes reasoning visible at all on that wire.
            Reasoning = turnConfig.Effort is not { Effort: var effort }
                ? null
                : new ReasoningOptions
                {
                    Effort = effort,
                    Output = effort == ReasoningEffort.None
                        ? null
                        : ReasoningOutput.Summary
                },
            ResponseFormat = turnConfig.ResponseFormat is { } format
                ? ChatResponseFormat.ForJsonSchema(format.Schema, format.Name)
                : null,
            AdditionalProperties = BuildTurnProperties(conversationContext, turnConfig, steering, mocked, saysBeside)
        });
    }

    private AdditionalPropertiesDictionary BuildTurnProperties(
        ConversationContext? conversationContext, TurnConfig turnConfig, TurnSteering? steering, MockedWrites? mocked,
        Action<AgentResponseUpdate> saysBeside)
    {
        var properties = BuildConversationContextProperties(conversationContext);
        // Where a call that runs a worker says what the worker does (WorkerActivity), and the chat client
        // that its conversation is being summarised, on this turn's options alone: a worker's steps go
        // into the reply of the turn that ran it.
        properties[BesideReplyContent.OptionsKey] = saysBeside;
        // Where the tool loop reads it after each call, on this turn's options alone.
        if (steering is not null)
        {
            properties[TurnSteering.OptionsKey] = steering;
        }

        // The format a channel asks for is always strict: it parses the answer, so a hint is not
        // enough. The chat client reads this to send the schema strict and as written.
        if (turnConfig.ResponseFormat is not null)
        {
            properties[OpenRouterRequestOptions.StrictResponseFormatKey] = true;
        }

        // A level the library has no member for goes by its OpenRouter name; the options carry its nearest member.
        if (turnConfig.Effort is { OpenRouterName: { } name })
        {
            properties[OpenRouterRequestOptions.ExactReasoningEffortKey] = name;
        }

        // Nobody may be asked about an app's calls: the approval client refuses each that would be.
        if (turnConfig.App is not null)
        {
            properties[ToolApprovalChatClient.AsksNobodyKey] = true;

            // A check's ask writes nowhere: its file tools judge each write and make it nowhere (MockedWrites). Only
            // on an app's ask, the one turn a check makes.
            if (mocked is not null)
            {
                properties[MockedWrites.Key] = mocked;
            }
        }

        return properties;
    }

    // The 2026-07-28 protocol dropped MCP sessions: a server may no longer treat connection or
    // process identity as a proxy for conversation continuity, so every tools/call has to carry
    // its own context. The property bag is therefore built unconditionally -- an absent context
    // is a defect, not a mode.
    //
    // It is reported rather than thrown, deliberately. The context is metadata that only some
    // downstream servers consume (Library search scoping, WebSearch browser sessions); the LLM
    // turn itself does not need it. Throwing would trade a degraded tool call for a dead
    // user-facing turn, and it would do so on the whole of McpAgent, whose non-channel callers
    // (harnesses, benchmarks, any future non-channel trigger) legitimately run without one.
    // What this task exists to prevent is the SILENT omission, and an error log fixes that.
    private AdditionalPropertiesDictionary BuildConversationContextProperties(ConversationContext? conversationContext)
    {
        if (conversationContext is null)
        {
            _logger?.LogError(
                "Agent '{AgentName}' ran without a ConversationContext; MCP tool calls in this run carry no '{MetaKey}' _meta",
                _name, ChannelProtocol.ConversationContextMetaKey);
            return [];
        }

        return new AdditionalPropertiesDictionary { [ConversationContextMeta.OptionsKey] = conversationContext };
    }

    // The household's zone, which its day and its bare times are read in. One this host does not know
    // reads as the host's rather than failing the turn: accounts checked the name against a zone list
    // of its own when it was saved.
    private TimeZoneInfo Zone => TimeZones.Named(_timeZone) ?? _timeProvider.LocalTimeZone;

    // Every section this agent has, handed to the composer as data. Nothing about the order lives
    // here any more: a section carries its own band, and what used to be a chain of Prepend and
    // Append calls with a comment each is now the manifest those comments moved into.
    private string BuildInstructions(ThreadSession session) =>
        Compose(common => common with
        {
            Description = _description,
            Selected = _selectedSections,
            Domain = _domainPrompts,
            FileSystem = session.FileSystemPrompts,
            Client = session.ClientManager.Prompts,
            Skills = session.Skills,
            CustomInstructions = _customInstructions
        });

    // A built app's ask is answered by the app's instructions in place of the persona, around what every
    // agent carries: the mounts, prompts and skills of the servers it declared, and the agent's day, zone
    // and language, as for any turn.
    private string BuildAppInstructions(AppTurn app, ThreadSession? session) =>
        Compose(common => common with
        {
            FileSystem = session?.FileSystemPrompts ?? [],
            Client = session?.ClientManager.Prompts ?? [],
            Skills = session?.Skills ?? [],
            AppInstructions = app.Instructions
        });

    // What every prompt of this agent carries whatever it is built from — who it is, its language, and its
    // household's day and zone — shaped into a persona's prompt or an app's.
    private string Compose(Func<PromptContext, PromptContext> shape)
    {
        var zone = Zone;
        var assembly = PromptComposer.Compose(shape(new PromptContext
        {
            AgentId = _agentId,
            Name = _promptName,
            Language = _language,
            Now = TimeZoneInfo.ConvertTime(_timeProvider.GetUtcNow(), zone),
            // Named only where it is not the host's own: the home's agents read the prompt they always
            // read, and a household elsewhere is told whose eight o'clock it is.
            TimeZone = zone.Id == _timeProvider.LocalTimeZone.Id ? null : zone.Id
        }));

        ReportPromptWarnings(assembly);

        return assembly.Text;
    }

    // Reported once per distinct set, because instructions are rebuilt for every turn: a server
    // whose prompt grew past its budget would otherwise say so on every turn of every conversation
    // for as long as it stayed that way. The budget tests are what fail a build over it; this is
    // what tells a running deployment which section changed under it.
    private void ReportPromptWarnings(PromptAssembly assembly)
    {
        if (assembly.Warnings.Count == 0)
        {
            return;
        }

        var reported = string.Join("; ", assembly.Warnings);
        if (Interlocked.Exchange(ref _reportedPromptWarnings, reported) == reported)
        {
            return;
        }

        _logger?.LogWarning(
            "Agent '{AgentName}' assembled a system prompt of {Tokens} tokens with {Count} manifest " +
            "warning(s): {Warnings}",
            _name, assembly.TokenCount, assembly.Warnings.Count, reported);
    }

    // Asked by the conversation before each later turn, of the same view the agent was built from,
    // which the reader keeps a moment and drops when the accounts service announces a save. A view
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
            return (await _household(ct)).AsBuilt(_agentId) is { } now && now != _builtFrom;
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
            return await GetOrCreateSessionAsync(thread, declared, [], ct);
        }

        await DisposeThreadSessionAsync(thread);
        return null;
    }

    // Reconciled at every turn's start. The household's servers and (for an agent opted in) its
    // machines are asked again — a lookup, not a dial — and a session built with the very servers
    // found now is the one this turn runs in. One that came online since, went offline, or
    // reconnected as a new generation of its tunnel makes
    // this turn build a new session in its place, so a server joins or leaves between turns and a
    // session's tools never change under it (ADR 0012). Turns of one conversation group run one at a
    // time, so the session replaced has no call in flight.
    private async Task<ReconciledSession> GetOrCreateSessionAsync(
        AgentSession thread, SessionReach sessionReach, IReadOnlyList<AIFunction> domainTools, CancellationToken ct)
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
                _name, _userId, _description, domainTools, _filesystemEnabledTools, _loggerFactory,
                _promptCache, _readImages, _bridge, _noTools, _withheldTools, _callTokens,
                // A write's bare time is read in the household's zone, as the server that keeps the
                // schedule reads it, so the delegation describes the same instant the server will
                // fire at.
                Zone), ct);

            var reconciled = new ReconciledSession(newSession, reached);
            _threadSessions[thread] = reconciled;
            return reconciled;
        }, ct);
    }
}