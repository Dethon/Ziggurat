using Domain.Security;
using Infrastructure.Agents;
using Infrastructure.Agents.Mcp;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;

namespace Tests;

// Mount discovery over clients a test dialled itself, each as a session build would have recorded it
// (DialledServer): its tools listed once, and whether it is somebody's machine.
internal static class Discovery
{
    public static Task<IReadOnlyList<string>> MountAsync(VirtualFileSystemRegistry registry, params McpClient[] clients) =>
        MountAsync(registry, isMachine: false, clients);

    public static Task<IReadOnlyList<string>> MountMachineAsync(VirtualFileSystemRegistry registry, McpClient client) =>
        MountAsync(registry, isMachine: true, client);

    private static async Task<IReadOnlyList<string>> MountAsync(
        VirtualFileSystemRegistry registry, bool isMachine, params McpClient[] clients) =>
        await McpFileSystemDiscovery.DiscoverAndMountAsync(
            await Task.WhenAll(clients.Select(async client => new DialledServer(
                client, ServerAddress.FromUrl("http://localhost/mcp")!, [.. await client.ListToolsAsync()], isMachine, new ServerLink()))),
            registry,
            NullLogger.Instance,
            CancellationToken.None);
}