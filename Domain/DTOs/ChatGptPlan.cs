using JetBrains.Annotations;

namespace Domain.DTOs;

// A household's ChatGPT plan as its readers know it: which sign-in it is (opaque, another for every
// sign-in, so what was kept of an earlier one is never used for this) and the models OpenAI lists for
// it, by OpenAI's own names. Never a token: the accounts service alone holds those, and hands the agent
// a short-lived one when a call is made.
[PublicAPI]
public sealed record ChatGptPlan(string Connection, IReadOnlyList<string> Models)
{
    // OpenRouter's spelling of OpenAI's models, which every configured model id is in.
    private const string Vendor = "openai/";

    public bool Serves(string model) => NameOf(model) is not null;

    // What OpenAI calls the model OpenRouter calls this, or null for one the plan does not serve.
    public string? NameOf(string model) =>
        model.StartsWith(Vendor, StringComparison.OrdinalIgnoreCase)
            ? Models.FirstOrDefault(name => model.AsSpan(Vendor.Length).Equals(name, StringComparison.OrdinalIgnoreCase))
            : null;

    public bool Equals(ChatGptPlan? other) =>
        other is not null && Connection == other.Connection && Models.SequenceEqual(other.Models, StringComparer.Ordinal);

    public override int GetHashCode() => HashCode.Combine(Connection, Models.Count);
}