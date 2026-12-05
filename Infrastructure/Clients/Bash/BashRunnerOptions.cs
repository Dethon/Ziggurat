using Domain.Tools.Files;

namespace Infrastructure.Clients.Bash;

public record BashRunnerOptions
{
    public required string ContainerRoot { get; init; }
    public required int DefaultTimeoutSeconds { get; init; }
    public required int MaxTimeoutSeconds { get; init; }
    public required int OutputCapBytes { get; init; }

    // Exactly what a command's environment holds, or null to inherit the server's. The sandbox
    // sets it (CommandEnvironment.Minimal); an outpost leaves it null, because there the command
    // runs on its operator's own machine as its operator, in the environment they started it with.
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    // The sandbox's workspaces, for the runner with no launcher to mount one: it goes to the
    // conversation's directory itself. Null on an outpost, which has no conversations to keep apart.
    public SandboxDirectories? Directories { get; init; }
}