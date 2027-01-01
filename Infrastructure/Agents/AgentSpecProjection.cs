using Domain.Agents;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Tunnel;
using Domain.Prompts;
using Domain.Security;
using Domain.Tools.FileSystem;
using Domain.Tools.Web;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Agents;

// The two entry points read side by side. A difference between a top-level agent and a
// subagent belongs here, as a field with a value, and never downstream as an argument one
// path stops passing.
internal static class AgentSpecProjection
{
    public static AgentSpec ForAgent(
        AgentDefinition definition,
        AgentKey agentKey,
        string userId,
        OpenRouterConfig openRouterConfig,
        IPatchableModelSource patchableModels,
        string? lemonadeHostAddress,
        McpCredentials credentials,
        DeploymentEndpoints deployment,
        ILogger? logger,
        string? tenantId = null,
        HouseholdAgents? household = null,
        TimeProvider? clock = null,
        string? besideConversationId = null) => new()
        {
            NoTools = RefuseFeaturesWithoutTools(definition),
            WithheldTools = new HashSet<string>(),
            AgentId = definition.Id,
            DisplayName = $"{definition.Name}-{agentKey.ConversationId}",
            PromptName = definition.Name,
            Description = definition.Description ?? "",
            MetricsAgentName = definition.Name,
            RoutingSessionId = RoutingSession(
                definition, besideConversationId ?? agentKey.ConversationId, tenantId, clock ?? TimeProvider.System),
            ConversationId = agentKey.ConversationId,
            UserId = userId,
            Model = definition.Model,
            MaxContextTokens = definition.MaxContextTokens ?? openRouterConfig.MaxContextTokens,
            ReasoningEffort = definition.ReasoningEffort,
            ProviderRouting = ProviderRoutingResolver.Resolve(
                definition.ProviderRouting, openRouterConfig.ProviderRouting,
                definition.Model, definition.Id, logger),
            // Every endpoint a definition names is dialled as configured, but only the ones the
            // deployment's own settings name present a deployment credential, each its own server's.
            // A built-in agent's all do; a registered agent's are whatever the registration said,
            // and no credential may follow it to an address of its choosing. Dynamic endpoints — the
            // household's live outposts — are merged in downstream, each through its own tunnel.
            //
            // A household's own server is named rather than addressed, and presents no deployment
            // credential: its tunnel's client presents the tunnel's own (OwnServerEndpoints).
            McpServerEndpoints = Endpoints(definition, credentials, deployment, household?.SharedServers ?? new SharedServers()),
            TenantId = tenantId,
            // Who pays was settled where the household was read: a household that cannot pay never
            // reaches here.
            Key = household?.Payer?.Key,
            Plan = household?.Payer?.Plan,
            TimeZone = household?.TimeZone,
            MaxToolRounds = household?.MaxToolRounds,
            WithheldServers = household?.WithheldServers ?? [],
            UsesOutposts = definition.UsesOutposts,
            EnabledFeatures = definition.EnabledFeatures,
            FilesystemEnabledTools = ExtractFilesystemEnabledTools(definition.EnabledFeatures),
            WhitelistPatterns = definition.WhitelistPatterns,
            CustomInstructions = definition.CustomInstructions,
            PromptSections = ResolveSections(definition.Id, definition.PromptSections),
            Language = definition.Language,
            KeepsHistory = true,
            OwnHistory = agentKey.ToString(),
            MainChat = besideConversationId is null ? null : agentKey with { ConversationId = besideConversationId },
            PatchableModels = patchableModels,
            LemonadeHostAddress = lemonadeHostAddress
        };

    // A definition's endpoints as every session of it dials them: a turn's, and a registry read outside
    // any conversation (ViewerRegistries); each named as a built app's ask declares it.
    public static IReadOnlyList<McpServerEndpoint> Endpoints(
        AgentDefinition definition, McpCredentials credentials, DeploymentEndpoints deployment, SharedServers shared) =>
    [
        .. definition.McpServerEndpoints.Select(address => McpServerEndpoint.Of(
                address, server => deployment.Names(server) ? credentials.For(server) : null)
            with { ConfiguredName = shared.NameOf(address) })
    ];

    // A conversation keeps the session it was built with: a window that turns mid-conversation
    // moves the next conversation, not this one, whose history is already on its provider.
    //
    // The window is ours because OpenRouter's is no bound: it releases a session only after 60
    // minutes with no request (each resets it) or on a provider error, so a household that kept
    // talking would be held on one provider for good.
    private static string RoutingSession(
        AgentDefinition definition, string conversationId, string? tenantId, TimeProvider clock)
    {
        if (definition.SharedRoutingSessionMinutes is not { } minutes)
        {
            return $"{definition.Id}:{conversationId}";
        }

        if (minutes <= 0)
        {
            throw new InvalidOperationException(
                $"Agent '{definition.Id}': sharedRoutingSessionMinutes must be positive, not {minutes}");
        }

        var window = clock.GetUtcNow().ToUnixTimeSeconds() / (minutes * 60L);
        return $"{definition.Id}:household:{tenantId ?? "deployment"}:{window}";
    }

    public static AgentSpec ForSubAgent(
        SubAgentDefinition definition,
        SpawnContext spawn,
        OpenRouterConfig openRouterConfig,
        IPatchableModelSource patchableModels,
        string? lemonadeHostAddress,
        McpCredentials credentials,
        ILogger? logger)
    {
        var identity = $"subagent-{definition.Id}";
        // A subagent cannot spawn subagents.
        string[] enabledFeatures = [.. definition.EnabledFeatures
            .Where(f => !f.Equals("subagents", StringComparison.OrdinalIgnoreCase))];

        return new AgentSpec
        {
            AgentId = definition.Id,
            IsWorker = true,
            DisplayName = identity,
            PromptName = identity,
            Description = definition.Description ?? "",
            MetricsAgentName = definition.Name,
            // Fresh every spawn, so a subagent never shares the parent's prompt cache: its
            // static prefix is its own instructions and its own tools, and sticking it to the
            // parent's session would route the two to the same cached prefix.
            RoutingSessionId = $"{identity}:{Guid.NewGuid():N}",
            // The parent's conversation, deliberately: a subagent acts on the parent's behalf,
            // so its metrics answer "which conversation was this slow subagent running in".
            ConversationId = spawn.ConversationId,
            UserId = spawn.UserId,
            // The parent's, both of them. A worker's own model made a delegated task a different
            // model's answer inside the parent's turn — which nobody choosing a model for an agent
            // was choosing — and its own routing named providers for a model it no longer names.
            // Already resolved, advisories included, where the parent's spec was built.
            Model = spawn.Model,
            MaxContextTokens = definition.MaxContextTokens ?? openRouterConfig.MaxContextTokens,
            ReasoningEffort = definition.ReasoningEffort,
            ProviderRouting = spawn.ProviderRouting,
            // A worker's endpoints are the deployment's servers as much as its parent's are.
            // A worker's definition is the deployment's own — nothing registers one — so every
            // endpoint it names is a deployment server.
            // Less the shared servers its parent's household turned off: a profile is the deployment's,
            // shared by every household's agents, and a feature off is off for their workers too.
            // And less every server its parent does not name: a profile names all a worker may ever be
            // given, so that the worker of an agent that builds apps can read them, and the parent's
            // own list is what keeps the worker of a narrower agent as narrow. Left out of the list
            // rather than withheld at the turn, so the worker neither dials nor names them.
            McpServerEndpoints =
            [
                .. definition.McpServerEndpoints
                    .Where(address => !SharedServers.Names(spawn.WithheldServers ?? [], address))
                    .Where(address => spawn.Servers is not { } parents || NamedAmong(parents, address))
                    .Select(address => McpServerEndpoint.Of(address, credentials.For))
            ],
            // The parent's household, whose servers the worker reaches as its parent does, and whose
            // day its prompt names.
            TenantId = spawn.TenantId,
            // And on its key and its plan: a worker's calls are its parent household's as much as its
            // parent's are.
            Key = spawn.Key,
            Plan = spawn.Plan,
            TimeZone = spawn.TimeZone,
            MaxToolRounds = spawn.MaxToolRounds,
            WithheldServers = spawn.WithheldServers ?? [],
            // Two yeses, and neither alone is enough. The parent's is the ceiling — a subagent
            // acts on its behalf and cannot reach a machine it could not — and the definition's
            // is what keeps a narrow worker off the machines: the list of subagents is shared by
            // every agent that enables the feature, so inheriting the parent's flag alone would
            // hand a newly added profile every registered laptop. What is inherited is the flag
            // and never a set of machines: the session build below asks the registry itself, so
            // a subagent mounts whatever is live when it is spawned. See docs/adr/0028.
            UsesOutposts = spawn.UsesOutposts && definition.UsesOutposts,
            // A worker that meets a login wall reports it to its parent, which can start the
            // handoff in the conversation the person is in; the logins page is the person's too.
            WithheldTools = new HashSet<string> { WebLoginTool.Name, WebHandoffTool.Name, WebLoginsTool.Name },
            EnabledFeatures = enabledFeatures,
            // A worker has no person: its answer goes to its parent, whose reply is what hands a file over.
            FilesystemEnabledTools = ExtractFilesystemEnabledTools(enabledFeatures)
                .Except([VfsFileShowTool.Key], StringComparer.OrdinalIgnoreCase)
                .ToHashSet(StringComparer.OrdinalIgnoreCase),
            WhitelistPatterns = spawn.WhitelistPatterns,
            CustomInstructions = definition.CustomInstructions,
            PromptSections = ResolveSections(definition.Id, definition.PromptSections),
            Language = definition.Language,
            // A kept run is the worker's own history, under the run's key: read through a summary of
            // its own once it grows past the size its model is summarised at, which is its parent's model
            // and so its parent's size.
            KeepsHistory = spawn.Run is not null,
            OwnHistory = spawn.Run?.ToString(),
            // A subagent mounts the machines it was given and judges none of them. The verdict is
            // the answer to "did the agent you registered with mount you", and a subagent is not
            // that agent: its endpoint list is its own, so it can reach a different verdict for
            // the same machine, and writing it would report a collision inside somebody's
            // delegated task as the operator's name being taken.
            // The parent's whitelist, because the parent's model on a turn the person moved
            // elsewhere is the model that turn asked for. The run tool writes that model onto the
            // worker's request and the worker resolves it here exactly as the parent did, so the
            // two cannot disagree — including for the local box, whose refusal names the address.
            PatchableModels = patchableModels,
            LemonadeHostAddress = lemonadeHostAddress
        };
    }

    // An own server is named, and is the same server only under the same name; a shared one is
    // addressed, and compared as a server.
    private static bool NamedAmong(IReadOnlyList<string> servers, string endpoint) =>
        TunnelCredentialProtocol.IsServerName(endpoint)
            ? servers.Contains(endpoint, StringComparer.Ordinal)
            : SharedServers.Names(servers, endpoint);

    // A feature is tools, and an outpost is a mount; an agent that calls nothing given either would
    // be configured for something it silently never does. Refused where it was written.
    private static bool RefuseFeaturesWithoutTools(AgentDefinition definition) =>
        !definition.NoTools || (definition.EnabledFeatures.Length == 0 && !definition.UsesOutposts)
            ? definition.NoTools
            : throw new InvalidOperationException(
                $"Agent '{definition.Id}' calls no tools (noTools) and yet enables " +
                $"{(definition.UsesOutposts ? "outposts" : string.Join(", ", definition.EnabledFeatures))}.");

    // A name nothing declares is a configuration error and is refused here, where the name was
    // written. Assembling the rest and going on would start an agent missing exactly the behaviour
    // somebody added a line to give it, and nothing downstream would ever mention it again.
    private static IReadOnlyList<PromptSection> ResolveSections(string agentId, IEnumerable<string> names)
    {
        return
        [
            .. names.Select(name => PromptManifest.Selected(name) ?? throw new InvalidOperationException(
                $"Agent '{agentId}' names prompt section '{name}', which the manifest does not " +
                $"declare as selectable. Available: {string.Join(", ", PromptManifest.SelectableSections)}."))
        ];
    }

    public static IReadOnlySet<string> ExtractFilesystemEnabledTools(IEnumerable<string> enabledFeatures)
    {
        var fsParts = enabledFeatures
            .Select(f => f.Split('.', 2))
            .Where(p => p[0].Equals("filesystem", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (fsParts.Count == 0)
        {
            return new HashSet<string>();
        }

        if (fsParts.Any(p => p.Length == 1))
        {
            return FileSystemToolFeature.AllToolKeys;
        }

        return fsParts
            .Where(p => p.Length == 2)
            .Select(p => p[1])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}