using Domain.Tools.Files;

namespace Infrastructure.Clients.Bash;

public record BashRunnerOptions
{
    public required string ContainerRoot { get; init; }
    public required int DefaultTimeoutSeconds { get; init; }
    public required int MaxTimeoutSeconds { get; init; }
    public required int OutputCapBytes { get; init; }

    // Exactly what a command's environment holds, or null to inherit the server's. The sandbox
    // sets it (CommandEnvironment.Minimal); an outpost gives what its operator started it with, less its
    // own credential, because there the command runs on their own machine as them.
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    // The sandbox's workspaces, for the runner with no launcher to mount one: it goes to the
    // conversation's directory itself. Null on an outpost, which has no conversations to keep apart.
    public SandboxDirectories? Directories { get; init; }
}