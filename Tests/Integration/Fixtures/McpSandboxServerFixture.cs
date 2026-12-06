using System.Net;
using System.Runtime.InteropServices;
using Domain.Contracts;
using Domain.Tools.Config;
using Domain.Tools.Files;
using Infrastructure.Clients;
using Infrastructure.Clients.Bash;
using Infrastructure.Utils;
using Mcp.Hosting;
using McpServerSandbox.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests.Integration.Fixtures;

public class McpSandboxServerFixture : IAsyncLifetime
{
    private IHost _host = null!;

    public string McpEndpoint { get; private set; } = null!;
    public string SandboxRoot { get; private set; } = null!;
    public string HomeDir { get; private set; } = null!;
    public string WorkspacesDir { get; private set; } = null!;

    // The mount a command with no conversation of its own runs in.
    public string WorkspaceDir { get; private set; } = null!;

    private string? _root;

    public async Task InitializeAsync()
    {
        Skip.IfNot(RuntimeInformation.IsOSPlatform(OSPlatform.Linux), "Sandbox integration tests require Linux bash");

        SandboxRoot = "/";
        // One directory holds them all, so the teardown that removes it leaves nothing: beside one another
        // in the temp directory, the home alone was removed and the other four stayed, run after run.
        _root = Path.Combine(Path.GetTempPath(), $"mcp-sandbox-{Guid.NewGuid()}");
        HomeDir = Path.Combine(_root, "home");
        Directory.CreateDirectory(HomeDir);

        var settings = new McpSettings
        {
            ContainerRoot = SandboxRoot,
            HomeDir = HomeDir,
            WorkspaceDir = Path.Combine(_root, "workspace"),
            WorkspacesDir = Path.Combine(_root, "workspaces"),
            TmpDir = Path.Combine(_root, "tmp"),
            TmpsDir = Path.Combine(_root, "tmps"),
            DefaultTimeoutSeconds = 30,
            MaxTimeoutSeconds = 120,
            OutputCapBytes = 65536,
            Mcp = McpTestSecret.Gate
        };

        var (port, app) = await TestPort.StartWebAsync(port =>
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port));

            builder.Services
                .AddTransient<LibraryPathConfig>(_ => new LibraryPathConfig(settings.ContainerRoot))
                .AddTransient<IFileSystemClient, LocalFileSystemClient>()
                .AddSingleton(new BashRunnerOptions
                {
                    ContainerRoot = settings.ContainerRoot,
                    DefaultTimeoutSeconds = settings.DefaultTimeoutSeconds,
                    MaxTimeoutSeconds = settings.MaxTimeoutSeconds,
                    OutputCapBytes = settings.OutputCapBytes,
                    Directories = settings.Directories,
                    Environment = CommandEnvironment.Minimal(settings.WorkspaceDir, settings.HomeDir, System.Environment.GetEnvironmentVariable)
                })
                .AddSingleton<ICommandRunner, BashRunner>()
                .AddSingleton(sp => new SandboxFileSystem(
                    "sandbox",
                    "Linux sandbox container.",
                    sp.GetRequiredService<IFileSystemClient>(),
                    new LibraryPathConfig(settings.ContainerRoot),
                    TextFileExtensions.Default,
                    sp.GetRequiredService<ICommandRunner>(),
                    settings.Directories))
                .AddToolServer(settings, ToolResponse.Create)
                .AddFileSystemTools<SandboxFileSystem>()
                .AddFileSystemResource<SandboxFileSystem>()
                .AddKeptConversations(sp => (IKeptConversations)sp.GetRequiredService<ICommandRunner>());

            var built = builder.Build();
            built.MapMcp("/mcp");
            return built;
        });
        _host = app;

        WorkspacesDir = settings.WorkspacesDir;
        WorkspaceDir = settings.WorkspaceDir;
        McpEndpoint = $"http://localhost:{port}/mcp";
    }

    public async Task DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        try
        {
            if (_root is not null && Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }
}