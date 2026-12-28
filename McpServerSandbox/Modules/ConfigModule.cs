using Domain.Contracts;
using Domain.Prompts;
using Domain.Tools.Config;
using Domain.Tools.Files;
using Infrastructure.Clients;
using Infrastructure.Clients.Bash;
using Infrastructure.Metrics;
using Infrastructure.Tunnels;
using Infrastructure.Utils;
using Mcp.Hosting;
using McpServerSandbox.McpPrompts;
using McpServerSandbox.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace McpServerSandbox.Modules;

public static class ConfigModule
{
    public static IServiceCollection ConfigureMcp(this IServiceCollection services, McpSettings settings)
    {
        services
            .AddTransient<LibraryPathConfig>(_ => new LibraryPathConfig(settings.ContainerRoot))
            .AddTransient<IFileSystemClient, LocalFileSystemClient>()
            .AddSingleton(new BashRunnerOptions
            {
                ContainerRoot = settings.ContainerRoot,
                DefaultTimeoutSeconds = settings.DefaultTimeoutSeconds,
                MaxTimeoutSeconds = settings.MaxTimeoutSeconds,
                OutputCapBytes = settings.OutputCapBytes,
                // The server's environment holds the deployment's MCP secret; a command gets none of it.
                Directories = settings.Directories,
                Environment = CommandEnvironment.Minimal(
                    settings.WorkspaceDir, settings.HomeDir, System.Environment.GetEnvironmentVariable)
            })
            .AddSingleton<ICommandRunner>(sp => settings.LauncherSocket is { Length: > 0 } socket
                ? new LauncherRunner(sp.GetRequiredService<BashRunnerOptions>(), socket, settings.VfsBridgeUrl)
                : new BashRunner(sp.GetRequiredService<BashRunnerOptions>()))
            .AddSingleton(sp => new SandboxFileSystem(
                "sandbox",
                // The reusable disk root takes the mount's prose the same way it takes its name.
                "Linux sandbox container — supports command execution via fs_exec (bash, python3, "
                + "pip, git, curl, jq, node and npm, and duckdb and polars for tables). A workspace of this conversation's own, a home every conversation shares, ephemeral "
                + "system dirs, full outbound network, no inbound ports. Inside a command, the "
                + "session's other mounts are directories too. See the Sandbox Filesystem prompt "
                + "for limits.",
                sp.GetRequiredService<IFileSystemClient>(),
                new LibraryPathConfig(settings.ContainerRoot),
                sp.GetRequiredService<ICommandRunner>(),
                settings.Directories,
                // Where every conversation's workspace is, which no command can list or enter by name.
                new ArrivingFiles(settings.Directories.Workspaces, TimeProvider.System)))
            .AddToolServer(settings, ToolResponse.Create)
            .AddFileSystemTools<SandboxFileSystem>()
            .AddFileSystemResource<SandboxFileSystem>()
            // Both runners keep each conversation's own, and each knows how to end it.
            .AddKeptConversations(sp => (IKeptConversations)sp.GetRequiredService<ICommandRunner>())
            // The skill that teaches this server's tools ships beside them, built from the mount
            // the server publishes so the workspace it names is the one this deployment has.
            .AddSkill(SandboxSkill.Name, SandboxSkill.Description, sp =>
            {
                var sandbox = sp.GetRequiredService<SandboxFileSystem>();
                return SandboxSkill.Body(sandbox.MountPoint, sandbox.Workspace, sandbox.Shared, settings.ServesMounts);
            })
            // Blender is in this server's image, so what a model is made by ships here too.
            .AddSkills(BlenderModelingSkill.Text)
            .WithPrompts<McpSystemPrompt>();

        if (settings.Metrics.Url.Length > 0)
        {
            services.AddMetricsPublishing(BackCallTargets.SandboxHeartbeat, settings.Metrics);
        }

        return services;
    }
}