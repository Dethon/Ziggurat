using Microsoft.Extensions.AI;

namespace Domain.Tools.FileSystem;

// Whether a tool call would run with nobody asked, as the approval client would decide it right
// now: always approved, whitelisted, or remembered for this conversation. The approval client puts
// it on each call's own arguments, so a tool that acts on the conversation's behalf without a model
// call of its own — the exec bridge, answering a sandbox command's file operations — asks the same
// question the person's approval prompt answers, without guessing and without waiting on anyone.
public sealed class ToolPermission(Func<string, bool> runsUnasked)
{
    public static readonly object ContextKey = typeof(ToolPermission);

    // Nothing runs unasked: what a call with no approval client behind it gets.
    public static readonly ToolPermission None = new(_ => false);

    public static ToolPermission Of(AIFunctionArguments? arguments) =>
        arguments?.Context?.TryGetValue(ContextKey, out var view) == true && view is ToolPermission permission
            ? permission
            : None;

    public bool RunsUnasked(string toolName) => runsUnasked(toolName);

    // Whoever does a file tool's work with no call of the model's may do only what the session's own tool could,
    // unasked: one the agent was never given is refused too. Null where the tool would run.
    public ToolErrorResult? Refusal(string toolName, Func<string, bool>? offered)
    {
        var callable = FileSystemToolFeature.Callable(toolName);
        if (!(offered?.Invoke(toolName) ?? true))
        {
            return ToolError.PermissionDenied(
                $"{callable} is not one of this agent's tools, so it cannot run here either.",
                "Do it with a tool the agent has, or not at all.");
        }

        return RunsUnasked(callable)
            ? null
            : ToolError.PermissionDenied(
                $"{callable} would ask the person before it ran, so it cannot run here unasked.",
                "Use the file tool itself, where the person can be asked, or whitelist it for the agent.");
    }
}