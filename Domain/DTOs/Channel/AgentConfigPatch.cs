using JetBrains.Annotations;

namespace Domain.DTOs.Channel;

[PublicAPI]
public record AgentConfigPatch
{
    // The efforts every model is offered; the WebChat effort dropdown offers these, and beside them
    // the ones the picked model alone takes (PatchableModel.Efforts).
    public static readonly IReadOnlyList<string> SupportedEfforts =
        ["none", "minimal", "low", "medium", "high", "xhigh", "max"];

    // No fixed effort: the model works until it is done, within a deadline its provider keeps. An effort
    // of the models that say they take it, and the most any other does.
    public const string PersistentEffort = "persistent";

    public string? Model { get; init; }
    public string? ReasoningEffort { get; init; }
}