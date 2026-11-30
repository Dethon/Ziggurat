using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs;
using Domain.Outposts;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Infrastructure.Agents.Mcp;

internal static class McpFileSystemDiscovery
{
    private const string ResourcePrefix = "filesystem://";

    // Answers the mount names it refused, because a shadowed mount is the one way a filesystem can
    // be perfectly valid and simply not there.
    public static async Task<IReadOnlyList<string>> DiscoverAndMountAsync(
        IReadOnlyList<McpClient> clients,
        IReadOnlySet<McpClient> dynamicClients,
        VirtualFileSystemRegistry registry,
        ILogger logger,
        CancellationToken ct,
        TimeZoneInfo? localZone = null)
    {
        var perClient = await Task.WhenAll(clients
            .Where(c => c.ServerCapabilities.Resources is not null)
            .Select(async client => (
                Mounts: await GatherMountsAsync(client, logger, localZone, ct),
                Registered: dynamicClients.Contains(client))));

        // In the order the endpoints were dialled. A mount point already taken is a collision the
        // newcomer loses: it is shadowed, the existing mount is untouched, and the fact is logged,
        // because at the machine this looks exactly like a tunnel that opened and a mount that
        // never appeared. Outposts publish machine addresses, so the newcomer that loses is a
        // machine whose name another machine already has.
        var shadowed = new List<string>();
        foreach (var (mount, backend, registered) in perClient
                     .SelectMany(c => c.Mounts.Select(m => (m.Mount, m.Backend, c.Registered))))
        {
            // What keeps a machine apart from the deployment's mounts — never served into a sandbox
            // command, listed as a machine — reads its address, and the address is the machine's
            // own word. Which endpoints are machines is this hub's own knowledge (an outpost's
            // tunnel): a mount from one that is not at a machine address would pass for a
            // deployment mount, so it is not mounted, and is answered with the shadowed.
            if (registered && !OutpostMountPoint.Addresses(mount.MountPoint))
            {
                shadowed.Add(mount.Name);
                logger.LogWarning(
                    "Filesystem '{Name}' is served by an outpost but publishes '{MountPoint}', which "
                    + "is not a machine address ({Scheme}<name>), so it was not mounted",
                    mount.Name, mount.MountPoint, OutpostMountPoint.Scheme);
                continue;
            }

            if (registry.TryMount(mount, backend, out var refusal))
            {
                logger.LogInformation("Discovered filesystem '{Name}' at mount point '{MountPoint}'",
                    mount.Name, mount.MountPoint);
                continue;
            }

            shadowed.Add(mount.Name);
            if (refusal is not null)
            {
                logger.LogWarning(
                    "Filesystem '{Name}' declares a union at '{MountPoint}' but was not mounted as a member: {Refusal}",
                    mount.Name, mount.MountPoint, refusal);
                continue;
            }

            logger.LogWarning(
                "Filesystem '{Name}' is shadowed: mount point '{MountPoint}' is already another "
                + "mount's, so it was not mounted and the existing one is untouched",
                mount.Name, mount.MountPoint);
        }

        return shadowed;
    }

    private static async Task<IReadOnlyList<(FileSystemMount Mount, McpFileSystemBackend Backend)>> GatherMountsAsync(
        McpClient client, ILogger logger, TimeZoneInfo? localZone, CancellationToken ct)
    {
        var resources = await client.ListResourcesAsync(cancellationToken: ct);
        var filesystemResources = resources
            .Where(r => r.Uri.StartsWith(ResourcePrefix, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (filesystemResources.Count == 0)
        {
            return [];
        }

        // Tool registration is per server, so the tool list is the union of every filesystem the
        // server serves; each resource says which of them are its own, and a resource from before
        // that says nothing gets the whole list. The backends get the whole set, not just the
        // model-facing part of it: the move-out check is advertised like any other operation, and
        // the proxy asks it only of a mount that has it.
        var advertisedTools = await client.ListToolsAsync(cancellationToken: ct);
        var advertised = AdvertisedOperations(advertisedTools.Select(t => t.Name));

        var mounts = await Task.WhenAll(filesystemResources.Select(async resource =>
        {
            try
            {
                var content = await client.ReadResourceAsync(resource.Uri, cancellationToken: ct);
                var text = string.Join("", content.Contents
                    .OfType<TextResourceContents>()
                    .Select(c => c.Text));

                var discovered = ReadMount(text, advertised);
                if (discovered is null)
                {
                    logger.LogWarning("Invalid filesystem resource metadata at {Uri}", resource.Uri);
                    return ((FileSystemMount Mount, McpFileSystemBackend Backend)?)null;
                }

                var (mount, operations) = discovered;
                var backend = new McpFileSystemBackend(client, mount.Name, operations, logger, localZone);
                return (mount, backend);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to read filesystem resource at {Uri}", resource.Uri);
                return null;
            }
        }));

        return mounts.Where(m => m is not null).Select(m => m!.Value).ToList();
    }

    // A server advertises exactly the fs_* tools its backend implements (an operation it never
    // overrode is never registered), so its advertised tool set is the single source of truth for
    // what its mounts can do. A server may publish a tool under a prefixed name, so the operation
    // is read off the suffix; a name that is no operation of ours is dropped.
    internal static IReadOnlySet<string> AdvertisedOperations(IEnumerable<string> advertisedToolNames)
    {
        var names = advertisedToolNames.ToList();
        return FileSystemOperations.All
            .Where(o => names.Any(name =>
                name.Equals(o.ToolName, StringComparison.Ordinal) ||
                name.EndsWith($"__{o.ToolName}", StringComparison.Ordinal)))
            .Select(o => o.ToolName)
            .ToHashSet(StringComparer.Ordinal);
    }

    // What the mount publishes to the model: the advertised operations it can call, named by the
    // domain-tool leaf name the LLM actually uses, in the operation list's canonical display order.
    // The transfer machinery's operations have no capability and so appear in no list.
    internal static IReadOnlyList<string> DeriveCapabilities(IReadOnlySet<string> advertisedOperations) =>
        FileSystemOperations.All
            .Where(o => o.Capability is not null && advertisedOperations.Contains(o.ToolName))
            .Select(o => o.Capability!)
            .ToList();

    // The mount a filesystem resource body describes and the operations it serves, or null for a
    // body that names no mount. The operations are the ones the resource publishes among those the
    // server advertised — a published operation with no tool behind it cannot be called — and the
    // server's whole set where the resource publishes none, as every server did before one could
    // serve several filesystems (an outpost or a kit server may still be that old).
    internal static DiscoveredMount? ReadMount(string json, IReadOnlySet<string> serverOperations)
    {
        var metadata = JsonSerializer.Deserialize<FileSystemResourceMetadata>(json, _metadataJson);
        if (metadata is null || string.IsNullOrEmpty(metadata.Name) || string.IsNullOrEmpty(metadata.MountPoint))
        {
            return null;
        }

        IReadOnlySet<string> operations = metadata.Operations is { } published
            ? published.Where(serverOperations.Contains).ToHashSet(StringComparer.Ordinal)
            : serverOperations;

        return new DiscoveredMount(new FileSystemMount(metadata.Name, metadata.MountPoint, metadata.Description ?? "")
        {
            Capabilities = DeriveCapabilities(operations),
            Workspace = metadata.Workspace,
            IsLandingTarget = metadata.LandingTarget,
            ShellReach = ParseShellReach(metadata.ShellReach),
            OccupiedNames = metadata.OccupiedNames,
            Union = metadata.Union is { RouteBy: { Length: > 0 } routeBy } union
                ? new FileSystemUnion(routeBy, union.Claims ?? [], union.Fallback)
                : null,
            EditMatching = Enum.TryParse<TextEditMatching>(metadata.EditMatching, ignoreCase: true, out var matching) && Enum.IsDefined(matching)
                ? matching
                : TextEditMatching.Unique,
            TakesBytes = operations.Contains($"fs_{FileSystemBackendBase.BlobWriteOperation}")
        }, operations);
    }

    internal sealed record DiscoveredMount(FileSystemMount Mount, IReadOnlySet<string> Operations);

    // A reach this agent does not know reads as none rather than refusing the mount: the mount
    // still works, and a screen that cannot place a shell does not pretend to.
    private static ShellReach? ParseShellReach(string? published) =>
        Enum.TryParse<ShellReach>(published, ignoreCase: true, out var reach) && Enum.IsDefined(reach)
            ? reach
            : null;

    private static readonly JsonSerializerOptions _metadataJson = new() { PropertyNameCaseInsensitive = true };

    // LandingTarget is not nullable: a server that predates the claim publishes no field, which
    // binds to false, and false is what a mount that never said so must mean. ShellReach is read as
    // a string for the same reason in the other direction: absent, null and unknown all mean none.
    // Operations is null where the server published none, which is not the empty list a mount
    // serving nothing would publish.
    // Union is null for a mount that keeps its mount point to itself, and one that names no pointer to
    // route by reads as none: with nothing to read, no new entry could be placed. EditMatching absent or unknown
    // reads as the disk's, the stricter: a judge of an edit then refuses more than the mount might, never less.
    private record FileSystemResourceMetadata(
        string Name, string MountPoint, string? Description, string? Workspace, bool LandingTarget,
        string? ShellReach, IReadOnlyList<string>? OccupiedNames, IReadOnlyList<string>? Operations,
        UnionMetadata? Union, string? EditMatching);

    private record UnionMetadata(string? RouteBy, IReadOnlyList<string>? Claims, bool Fallback);
}