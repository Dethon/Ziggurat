using Domain.Agents;
using Domain.DTOs.Channel;
using WebChat.Client.Models;

namespace WebChat.Client.State.AgentSettings;

public static class AgentSettingsSelectors
{
    // Whether a model runs on the Lemonade chat host, read off the id's namespace: the catalogue
    // carries no provider field, and the marker a person sees is the same convention routing uses.
    public static bool IsLemonadeModel(string? modelId) => LemonadeModelId.IsLemonade(modelId);

    public static string? ModelNameFor(AgentCatalogEntry agent, string? modelId) =>
        modelId is null
            ? null
            : agent.PatchableModels?.FirstOrDefault(m => m.Id == modelId)?.Name ?? modelId;

    // The efforts the picker offers for a model: the ones every model takes, then that model's own
    // (persistent reasoning, where its provider gives it). A model the catalogue does not list has none.
    public static IReadOnlyList<string> EffortsFor(AgentCatalogEntry agent, string? modelId) =>
        [.. agent.PatchableReasoningEfforts ?? AgentConfigPatch.SupportedEfforts, .. OwnEfforts(agent, modelId)];

    private static IReadOnlyList<string> OwnEfforts(AgentCatalogEntry agent, string? modelId) =>
        agent.PatchableModels?.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase))?.Efforts ?? [];

    // The picker's list, gathered under who made each model. The creator is the id's first segment,
    // as the provider's catalogue names it — the wire carries no such field, and an id is never
    // listed without one. Creators come in the order the catalogue first names one, so configuration
    // still decides what is on top; the Lemonade host's models are a group of their own, last.
    public static IReadOnlyList<ModelGroup> ModelGroups(IReadOnlyList<PatchableModel> models) =>
    [
        .. models
            .GroupBy(model => CreatorOf(model.Id), StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => IsLemonadeModel(group.First().Id))
            .Select(group => new ModelGroup(
                _creatorNames.GetValueOrDefault(group.Key, group.Key), [.. group]))
    ];

    // How a creator's slug is spelled for a person; one with no entry is shown as its slug.
    private static readonly Dictionary<string, string> _creatorNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["anthropic"] = "Anthropic",
        ["deepseek"] = "DeepSeek",
        ["google"] = "Google",
        ["lemonade"] = "Lemonade",
        ["meta"] = "Meta",
        ["mistralai"] = "Mistral",
        ["openai"] = "OpenAI",
        ["x-ai"] = "xAI",
        ["z-ai"] = "Z.ai"
    };

    // A leading tilde marks a routing alias and is no part of the creator's name.
    private static string CreatorOf(string modelId)
    {
        var id = modelId.TrimStart('~');
        var slash = id.IndexOf('/');
        return slash > 0 ? id[..slash] : "Other";
    }

    // What the next turn runs on: the open conversation's pick, a half it never picked the agent's own; with
    // none open, the last pick, which a new conversation is begun on. Sanitized alike either way.
    public static AgentModelSettings InEffect(AgentSettingsState state, StoredTopic? topic, AgentCatalogEntry agent) =>
        Sanitize(
            topic is null
                ? state.ByAgent.GetValueOrDefault(agent.Id) ?? new AgentModelSettings(null, null)
                : new AgentModelSettings(topic.ConfigPatch?.Model, topic.ConfigPatch?.ReasoningEffort),
            agent);

    // Both halves whether either is the agent's own or a person's pick: which of them is an override is the
    // accent's to say, not the label's to leave out.
    public static string Summary(AgentModelSettings settings, AgentCatalogEntry agent) =>
        string.Join(" · ", new[]
        {
            ModelNameFor(agent, settings.Model ?? agent.DefaultModel),
            settings.ReasoningEffort ?? agent.DefaultReasoningEffort
        }.Where(value => !string.IsNullOrWhiteSpace(value)));

    // The patch a turn of this conversation carries (a new one's, with none): only what differs from the
    // agent's own. A conversation of an agent this page no longer lists sends what it holds.
    public static AgentConfigPatch? GetConfigPatch(
        AgentSettingsState state, IReadOnlyList<AgentCatalogEntry> agents, string agentId, StoredTopic? topic)
    {
        var agent = agents.FirstOrDefault(a => a.Id == agentId);
        return agent is null ? topic?.ConfigPatch : PatchOf(InEffect(state, topic, agent), agent);
    }

    public static AgentConfigPatch? PatchOf(AgentModelSettings settings, AgentCatalogEntry agent)
    {
        var model = Differs(settings.Model, agent.DefaultModel) ? settings.Model : null;
        var effort = Differs(settings.ReasoningEffort, agent.DefaultReasoningEffort) ? settings.ReasoningEffort : null;
        return model is null && effort is null
            ? null
            : new AgentConfigPatch { Model = model, ReasoningEffort = effort };
    }

    // The model a person picked is theirs and is never edited here. A model the catalogue stopped
    // listing used to be swapped for the agent's default, which quietly changed what answered:
    // most sharply when the Lemonade chat host goes down, because discovery fails closed and
    // empties every one of its models at once, so the next turn went to a hosted provider with no
    // patch at all — unrefused, and extracted from. Keeping it sends it, and the server says what
    // it is: a Lemonade model it cannot serve fails the turn by name, a hosted one it does not
    // offer warns and answers on the agent's own. See docs/adr/0042.
    //
    // Effort still falls back. It is a small fixed vocabulary the server warns and continues on,
    // so a stale one costs nothing, and no host disappears underneath it. An effort of one model's
    // own is stale on any other: the pick is kept, and is in effect again on a model that takes it.
    public static AgentModelSettings Sanitize(AgentModelSettings settings, AgentCatalogEntry agent)
    {
        // No model stored is not a stale pick — it is a client that has never chosen — so it
        // still takes the agent's own, which is what the menu shows as selected.
        var model = settings.Model ?? agent.DefaultModel;
        var effortValid = settings.ReasoningEffort is { } effort &&
                          (agent.PatchableReasoningEfforts ?? []).Concat(OwnEfforts(agent, model)).Contains(
                              effort, StringComparer.OrdinalIgnoreCase);

        return new AgentModelSettings(
            model,
            effortValid ? settings.ReasoningEffort : agent.DefaultReasoningEffort);
    }

    private static bool Differs(string? selected, string? fallback) =>
        selected is not null && !string.Equals(selected, fallback, StringComparison.OrdinalIgnoreCase);
}

// One creator's models as the picker lists them, under the name a person reads.
public sealed record ModelGroup(string Creator, IReadOnlyList<PatchableModel> Models);