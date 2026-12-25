using Domain.Agents;
using Domain.DTOs.Channel;
using Domain.Extensions;
using Infrastructure.Agents.ChatClients;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Infrastructure.Agents;

// Both halves of a per-message config patch, and the response format the message asked for,
// resolved once for a turn. The values ride that turn's ChatOptions, so nothing per-request
// lives on the shared chat client and the model stamped on metrics is by construction the
// model the request ran on.
internal sealed record TurnConfig(
    string? ModelOverride, ReasoningLevel? Effort, ResponseFormat? ResponseFormat = null, AppTurn? App = null);

internal sealed class TurnConfigResolver(AgentSpec spec, ILogger? logger)
{
    private readonly ReasoningLevel? _reasoningEffort = ReasoningLevel.Parse(spec.ReasoningEffort);

    // None, or the group's, which carry what the turn needs beside the options rather than in their
    // place: the agent builds its own either way. Anything else is a caller's replacing them.
    public static bool AreTheAgentsToBuild(AgentRunOptions? options) => options is null or TurnRunOptions;

    // One resolution site for the whole patch, and one rejection rule for both fields: fall
    // back to the configured value and warn. A bad override never costs the user a turn, but
    // it never disappears silently either.
    public TurnConfig Resolve(IReadOnlyList<ChatMessage> messages, AgentRunOptions? suppliedOptions)
    {
        // A caller-supplied option set replaces everything TurnOptions would have built:
        // instructions, tools, reasoning effort and the config patch. Non-channel callers
        // (harnesses, benchmarks) legitimately do this, so it stays possible — but an agent
        // running stripped of what makes it that agent must not look like a normal turn.
        if (!AreTheAgentsToBuild(suppliedOptions))
        {
            logger?.LogWarning(
                "Agent '{AgentName}' ran with caller-supplied AgentRunOptions; this turn uses none of " +
                "its instructions, tools, reasoning effort or config patch",
                spec.DisplayName);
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
            string.Equals(patchedModel, spec.Model, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Return the whitelist's own casing, not the patch's: OpenRouter model IDs are lowercase
        // slugs, and stamping the patch's casing verbatim can turn a valid override into a
        // model-not-found error.
        var resolved = spec.PatchableModels.Ids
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
                throw spec.LemonadeHostAddress is { } address
                    ? new LemonadeChatHostException(
                        address, $"it does not offer the model '{LemonadeModelId.Bare(patchedModel)}'")
                    : LemonadeChatHostException.NoHost(LemonadeModelId.Bare(patchedModel));
            }

            LogRejectedPatch("model", patchedModel, spec.Model);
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
        logger?.LogWarning(
            "Rejected config patch {Field}={Value}; using {Fallback}", field, value, fallback ?? "unset");
    }
}