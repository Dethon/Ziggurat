using Domain.Security;
using Domain.Tools.Files;
using Infrastructure.Metrics;
using Mcp.Hosting;

namespace McpServerSandbox.Settings;

public record McpSettings : IMcpHostSettings
{
    // Its heartbeat, and its helpers', posted on its tunnel's metrics back-call (METRICS__URL): the
    // deployment's dashboard has no other way to see it. Unset outside a kit, which posts nothing.
    public MetricsFeedConfig Metrics { get; init; } = new();

    // This server's own credential, which its /mcp asks for (MCP__SHAREDSECRET).
    public McpGateSettings Mcp { get; init; } = new();

    public required string ContainerRoot { get; init; }

    // The household's volume, which every conversation reads and writes.
    public required string HomeDir { get; init; }

    // The one name each conversation finds its own workspace at — ADR-0025's workspace, which the
    // mount declares and an attachment lands in — and the volume the workspaces are kept in, one
    // directory per conversation. The launcher mounts the one over the other for a command and names
    // both itself (sandbox-launcher.rs), kept in step by hand. Not a working directory: exec means
    // the container root by the mount point, as every other tool does.
    public required string WorkspaceDir { get; init; }
    public required string WorkspacesDir { get; init; }

    // The same pairing for /tmp, which a command finds its conversation's own at: kept on the
    // container's own disk, so it is gone when the container is made again, as a /tmp is.
    public required string TmpDir { get; init; }
    public required string TmpsDir { get; init; }

    public SandboxDirectories Directories => new(HomeDir, WorkspaceDir, WorkspacesDir, TmpDir, TmpsDir);
    public required int DefaultTimeoutSeconds { get; init; }
    public required int MaxTimeoutSeconds { get; init; }
    public required int OutputCapBytes { get; init; }

    // Where the root launcher listens, announced by the launcher itself to the server it starts
    // (LAUNCHERSOCKET). Absent on a host with no launcher, which runs commands in-process.
    public string? LauncherSocket { get; init; }

    // Where the agent's exec bridge answers, as this container reaches it — topology, so compose
    // sets it. Absent, a command sees only the sandbox's own disk.
    public string? VfsBridgeUrl { get; init; }

    // A command sees the session's other mounts only with both: a launcher to mount them in the
    // command's namespace, and a bridge for its daemon to ask. What the prompt and the skill say
    // follows this, so they never promise mounts a command will not find.
    public bool ServesMounts => !string.IsNullOrEmpty(LauncherSocket) && !string.IsNullOrEmpty(VfsBridgeUrl);
}