using Domain.DTOs.Channel;
using Microsoft.Extensions.AI;

namespace Infrastructure.Agents;

// A turn's reasoning effort. Microsoft.Extensions.AI names five levels and OpenRouter takes seven:
// minimal sits below low, and max is a level of its own above xhigh. Each of those two is carried as
// its nearest library level, which every chat client understands, together with its OpenRouter name,
// which only the OpenRouter client sends (OpenRouterRequestOptions.ExactReasoningEffortKey). Persistent
// is carried the same way, above max: the client sends it only to a model that takes it.
internal readonly record struct ReasoningLevel(ReasoningEffort Effort, string? OpenRouterName = null)
{
    // Every value accepted here is one the WebChat menu offers: AgentConfigPatch.SupportedEfforts for
    // any model, persistent for the models that take it.
    public static ReasoningLevel? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.ToLowerInvariant() switch
        {
            "none" => new ReasoningLevel(ReasoningEffort.None),
            "minimal" => new ReasoningLevel(ReasoningEffort.Low, "minimal"),
            "low" => new ReasoningLevel(ReasoningEffort.Low),
            "medium" => new ReasoningLevel(ReasoningEffort.Medium),
            "high" => new ReasoningLevel(ReasoningEffort.High),
            "xhigh" or "extrahigh" or "extra-high" => new ReasoningLevel(ReasoningEffort.ExtraHigh),
            "max" => new ReasoningLevel(ReasoningEffort.ExtraHigh, "max"),
            AgentConfigPatch.PersistentEffort => new ReasoningLevel(ReasoningEffort.ExtraHigh, AgentConfigPatch.PersistentEffort),
            _ => throw new ArgumentException(
                $"Unknown reasoningEffort '{value}'. Valid values: {string.Join(", ", [.. AgentConfigPatch.SupportedEfforts, AgentConfigPatch.PersistentEffort])}.",
                nameof(value))
        };
    }

    public static ReasoningLevel? TryParse(string? value)
    {
        try
        {
            return Parse(value);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public override string ToString() => OpenRouterName ?? Effort.ToString();
}