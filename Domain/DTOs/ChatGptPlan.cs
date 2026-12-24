using JetBrains.Annotations;

namespace Domain.DTOs;

// A household's ChatGPT plan as its readers know it: which sign-in it is (opaque, another for every
// sign-in, so what was kept of an earlier one is never used for this) and the models OpenAI lists for
// it. Never a token: the accounts service alone holds those, and hands the agent a short-lived one when
// a call is made.
[PublicAPI]
public sealed record ChatGptPlan(string Connection, IReadOnlyList<ChatGptPlanModel> Models)
{
    // OpenRouter's spelling of OpenAI's models, which every configured model id is in.
    private const string Vendor = "openai/";

    // Whether OpenRouter may answer for OpenAI's models while the household has this plan: where the plan does
    // not take a call, or does not have the model. An owner's choice, on until they turn it off.
    public bool AllowsOpenRouter { get; init; } = true;

    public static bool IsOpenAis(string model) => model.StartsWith(Vendor, StringComparison.OrdinalIgnoreCase);

    public bool Serves(string model) => ModelOf(model) is not null;

    // The plan's model OpenRouter calls this, or null for one the plan does not serve.
    public ChatGptPlanModel? ModelOf(string model) =>
        IsOpenAis(model)
            ? Models.FirstOrDefault(m => model.AsSpan(Vendor.Length).Equals(m.Name, StringComparison.OrdinalIgnoreCase))
            : null;

    public bool Equals(ChatGptPlan? other) =>
        other is not null && Connection == other.Connection && AllowsOpenRouter == other.AllowsOpenRouter
        && Models.SequenceEqual(other.Models);

    public override int GetHashCode() => HashCode.Combine(Connection, Models.Count, AllowsOpenRouter);
}

// One model by OpenAI's own name, with the window OpenAI lists for it on the plan and the reasoning
// efforts it takes there, each null where OpenAI did not say. The window is kept as listed (it is part
// of the stored sign-in, read strictly) and nothing is cut to it: OpenAI takes far more.
[PublicAPI]
public sealed record ChatGptPlanModel(string Name, int? ContextWindow = null, IReadOnlyList<string>? Efforts = null)
{
    public bool Equals(ChatGptPlanModel? other) =>
        other is not null && Name == other.Name && ContextWindow == other.ContextWindow
        && (Efforts ?? []).SequenceEqual(other.Efforts ?? [], StringComparer.Ordinal);

    public override int GetHashCode() => HashCode.Combine(Name, ContextWindow);
}