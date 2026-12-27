using System.Collections;
using Domain.Contracts;
using Domain.Tools.Config;
using Domain.Tools.Files;
using Infrastructure.Clients;
using Infrastructure.Clients.Bash;
using Infrastructure.Utils;
using Mcp.Hosting;
using McpServerOutpost.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace McpServerOutpost.Modules;

public static class ConfigModule
{
    public static IServiceCollection ConfigureMcp(this IServiceCollection services, OutpostSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var root = new LibraryPathConfig(OutpostFileSystem.MountRoot);
        services
            .AddTransient<LibraryPathConfig>(_ => root)
            .AddTransient<IFileSystemClient, LocalFileSystemClient>();

        // One of two backend types, never one type with a flag. Capability is declared by
        // overriding and the registrar reflects over the type, so a backend that overrides exec
        // advertises exec whatever it was constructed with — the choice has to be which type gets
        // registered. Off is the default, because exposing somebody's files must not imply
        // exposing a shell on their computer.
        // No registration of its own: the tunnel the hosting library opens for it (OutpostSettings'
        // Mcp.Tunnel) is how the machine appears, and its closing is how it goes.
        return settings.Exec
            ? services.AddExecuting(settings, root)
            : services.AddReadOnly(settings);
    }

    private static IServiceCollection AddReadOnly(this IServiceCollection services, OutpostSettings settings)
    {
        services
            .AddSingleton(sp => new OutpostFileSystem(
                settings.Name,
                sp.GetRequiredService<IFileSystemClient>(),
                settings.WorkingDirectory,
                settings.AllowedExtensions(),
                Arriving(),
                settings.Jailed))
            .AddToolServer(settings, ToolResponse.Create)
            .AddFileSystemTools<OutpostFileSystem>()
            .AddFileSystemResource<OutpostFileSystem>();

        return services;
    }

    private static IServiceCollection AddExecuting(
        this IServiceCollection services, OutpostSettings settings, LibraryPathConfig root)
    {
        services
            .AddSingleton(new BashRunnerOptions
            {
                // The machine's root, so a command's working directory is spelled the way every
                // other path on this mount is. The confinement, where there is one, is the
                // outpost's own rule rather than this runner's.
                ContainerRoot = root.BaseLibraryPath,
                DefaultTimeoutSeconds = settings.DefaultTimeoutSeconds,
                MaxTimeoutSeconds = settings.MaxTimeoutSeconds,
                OutputCapBytes = settings.OutputCapBytes,
                Environment = OperatorsEnvironment(settings)
            })
            .AddSingleton<ICommandRunner, BashRunner>()
            .AddSingleton(sp => new ExecutingOutpostFileSystem(
                settings.Name,
                sp.GetRequiredService<IFileSystemClient>(),
                settings.WorkingDirectory,
                settings.AllowedExtensions(),
                Arriving(),
                settings.Jailed,
                sp.GetRequiredService<ICommandRunner>()))
            .AddToolServer(settings, ToolResponse.Create)
            .AddFileSystemTools<ExecutingOutpostFileSystem>()
            .AddFileSystemResource<ExecutingOutpostFileSystem>();

        return services;
    }

    // Where a machine's programs keep what is nobody's document, and so in no directory it is asked to serve. Nowhere to
    // be found for somebody with no home.
    private static ArrivingFiles Arriving() =>
        new(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { Length: > 0 } own ? own : null, TimeProvider.System);

    // A command runs in the environment its operator started the outpost with, less the tunnel credential, which is
    // there for the outpost alone. Told by its value: configuration reads it under more than one spelling.
    private static IReadOnlyDictionary<string, string> OperatorsEnvironment(OutpostSettings settings) =>
        Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
            .Select(variable => ((string)variable.Key, Value: (string?)variable.Value ?? ""))
            .Where(variable => variable.Value != settings.Credential)
            .ToDictionary();
}