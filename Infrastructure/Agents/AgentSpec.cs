using Domain.Agents;
using Domain.DTOs;
using Domain.Prompts;
using Infrastructure.Agents.ChatClients;

namespace Infrastructure.Agents;

// Everything needed to build one running agent, resolved at the moment it is built. A plain
// value with no live collaborators, so it can be logged and asserted on field by field as
// data. Every difference between a top-level agent and a subagent is a field with a value
// here, which is what lets the build step assemble both without ever asking which one it is.
public sealed record AgentSpec
{
    // The configured id, which is what a prompt section's audience and a routing default name. The
    // display name beside it carries the conversation and belongs to metrics; the prompt name is
    // what the identity section renders and carries no conversation, deliberately — it sits a
    // few hundred tokens into the instructions, and a conversation id there is what turned the
    // static prefix a chat host caches into one no other conversation could ever match.
    public required string AgentId { get; init; }
    public required string DisplayName { get; init; }
    public required string PromptName { get; init; }
    public required string Description { get; init; }
    // What the agent's figures are shown under; they are keyed by AgentId, which a rename leaves alone.
    public required string MetricsAgentName { get; init; }
    public required string RoutingSessionId { get; init; }
    public required string ConversationId { get; init; }
    public required string UserId { get; init; }

    // Whether the prompt says who opened the conversation. Not at a satellite, where anyone in the room
    // speaks next: every message says who sent it, and a name near the head of the prompt made each
    // person's another one to the provider's cache.
    public bool NamesItsPerson { get; init; } = true;

    public required string Model { get; init; }
    public int? MaxContextTokens { get; init; }
    public string? ReasoningEffort { get; init; }
    public ProviderRouting? ProviderRouting { get; init; }
    public required IReadOnlyList<McpServerEndpoint> McpServerEndpoints { get; init; }

    // The household this agent's turns are for, which a household server the endpoints name is
    // resolved against when a session is built. A worker's is its parent's. Null where the turn that
    // built the agent named none (it acted for nobody), and then no household server is reached.
    public string? TenantId { get; init; }

    // The household's own OpenRouter key every model call of this agent is sent with; null for the
    // home household's agents and every agent no household's configuration gave, which are sent with
    // the deployment's. A worker's is its parent's. It prints as nothing (ModelKey).
    public ModelKey? Key { get; init; }

    // The household's ChatGPT plan, which pays before the key for the models it serves; a worker's is its
    // parent's.
    public ChatGptPlan? Plan { get; init; }

    public ModelPayer Payer => new(TenantId, Key, Plan);

    // The zone that household's days are read in (an IANA name), which the prompt's date is given in;
    // null for agents no household's configuration gave, which read the host's.
    public string? TimeZone { get; init; }

    // How many rounds of tool calls one turn may run, the household's bound; null for none. A
    // worker's is its parent's.
    public int? MaxToolRounds { get; init; }

    // The shared servers that household's features turned off: its definitions come without them
    // already, and a worker this agent spawns drops them from its own profile's list.
    public IReadOnlyList<string> WithheldServers { get; init; } = [];

    // Whether the household's live outposts join the endpoint list above when a session is built. A deliberate
    // choice per agent, never a default.
    public bool UsesOutposts { get; init; }

    // Whether the servers above are dialled for their prompts alone. A subagent always calls
    // tools — it exists to do a delegated task — so only a definition can set it.
    public bool NoTools { get; init; }

    // Tools its servers offer that this agent is not given, by bare name. Empty for an agent; a
    // subagent is denied the login links (the handoff and the logins page), because its calls
    // carry its parent's conversation context and only a turn a person is in may send them one.
    public required IReadOnlySet<string> WithheldTools { get; init; }
    public required IReadOnlyList<string> EnabledFeatures { get; init; }

    // Derived from the enabled features by the projection rather than handed to the agent
    // separately: an omitted argument there disables the whole virtual filesystem in silence.
    public required IReadOnlySet<string> FilesystemEnabledTools { get; init; }
    public required string[] WhitelistPatterns { get; init; }

    // Whether it answers another agent, which its person never reads: what they are asked about each time
    // (AskedEachTime) is not this one's to ask.
    public bool IsWorker { get; init; }

    public string? CustomInstructions { get; init; }

    // Resolved from the definition's section names while the spec is projected, so an agent that
    // names a section nothing declares is refused where the name was written rather than assembled
    // one section short.
    public required IReadOnlyList<PromptSection> PromptSections { get; init; }
    public string? Language { get; init; }
    public required bool KeepsHistory { get; init; }

    // The key the history this agent's requests are is stored under: what a request is read through
    // the summary of (ConversationSummaries). An agent's conversation, or the run a worker was spawned
    // for (WorkerRunKey), which is no part of its parent's history and has a summary of its own. Null
    // for a worker whose run nothing keeps.
    public string? OwnHistory { get; init; }

    // The main chat's conversation, where this agent's is a side chat: its messages are read ahead of the side
    // chat's own, from the history kept under this key (RedisChatMessageStore).
    public AgentKey? MainChat { get; init; }

    // Asked per turn rather than copied here: part of the list is discovered while the agent
    // runs, so a spec holding the ids would refuse a model that appeared after it was built.
    public required IPatchableModelSource PatchableModels { get; init; }

    // The address the Lemonade chat host is configured at, carried here only so that refusing a
    // Lemonade model the host does not offer can name the box the person was asking for. Null
    // where no host is configured, which is also where no Lemonade model can ever be named.
    public string? LemonadeHostAddress { get; init; }

    // The Lemonade box the turn's household runs on — its own, or the deployment's for the home — or
    // none. A worker carries its parent's.
    public LemonadeHost? Lemonade { get; init; }
}