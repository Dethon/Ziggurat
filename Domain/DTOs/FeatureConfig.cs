using Domain.Agents;
using Domain.DTOs.Channel;

namespace Domain.DTOs;

// ConversationContextProvider is a delegate rather than a plain value because the parent's
// conversation context is per-turn while a FeatureConfig -- and every tool built from it -- is
// per-agent, and an agent instance serves every turn of a conversation activation. A captured
// value would therefore go stale (and be wrong outright when a later turn resolves a different
// delivery target). The delegate is invoked at tool-run time, inside the parent's own tool
// invocation, so what it returns is the context of the very turn that spawned the subagent.
// Whoever opened the conversation is nobody a tool acts for, so nothing here names them.
public record FeatureConfig(
    IReadOnlySet<string>? EnabledTools = null,
    // The worker of one run, and where that run is kept (WorkerRunKey): null where nothing keeps it.
    Func<SubAgentDefinition, WorkerRunKey?, DisposableAgent>? SubAgentFactory = null,
    Func<ConversationContext?>? ConversationContextProvider = null,
    // The conversation its workers' runs are kept under (WorkerRunKey), so a run can be continued and a
    // reload draws what it did. Null where the workers keep no history: a run is then over when it answers.
    AgentKey? RunsKeptUnder = null);