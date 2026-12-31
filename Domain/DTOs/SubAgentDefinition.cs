using JetBrains.Annotations;

namespace Domain.DTOs;

[PublicAPI]
public record SubAgentDefinition
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required string[] McpServerEndpoints { get; init; }
    public string? CustomInstructions { get; init; }

    // Absolute reply language. Null leaves the subagent free to follow the conversation.
    public string? Language { get; init; }
    public string[] EnabledFeatures { get; init; } = [];

    // Prompt sections this agent is given by name, from `PromptManifest.SelectableSections`. It is
    // how behaviour that used to sit in `customInstructions` as unreviewable prose becomes a
    // section with a purpose, a budget and a stated position in every conflict it takes part in.
    public string[] PromptSections { get; init; } = [];

    // Whether this subagent may see outposts, named as it is on an agent definition and half of
    // the answer: it reaches them only where its parent is opted in too. Nothing is opted in by
    // default, so a worker profile added to the file hands itself no machines — the same rule as
    // for an agent, applied a second time because the list of subagents is shared by every agent
    // that enables the feature. See docs/adr/0028.
    public bool UsesOutposts { get; init; }

    // How long a run works before it is paused between two of its steps, for its parent to look at how it goes
    // (PausedRun): a guard against one that goes in circles, never a deadline, since a long task is no fault.
    public TimeSpan PauseAfter { get; init; } = TimeSpan.FromMinutes(30);

    // The longest a parent may ask for in its place, or the look would never come.
    public TimeSpan MaxPauseAfter { get; init; } = TimeSpan.FromMinutes(120);

    // How long the step under way as the pause comes may still take before it is cut short. As long as the
    // longest command a sandbox runs (its MaxTimeoutSeconds), so one that is allowed is let finish.
    public TimeSpan MaxStep { get; init; } = TimeSpan.FromMinutes(30);

    public int? MaxContextTokens { get; init; }

    // No model and no provider routing: a worker runs the model its parent runs, served by
    // whoever serves its parent (`SpawnContext`). The effort stays its own — it is how hard this
    // profile's kind of task should be thought about, whichever model does the thinking.
    public string? ReasoningEffort { get; init; }
}