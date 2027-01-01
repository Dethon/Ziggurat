using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs;
using Domain.Outposts;
using Infrastructure.Utils;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Infrastructure.Agents.Mcp;

// One mount as its server described it, not yet read, and where the description was found, for the log.
internal sealed record MountDescription(string Source, string Json);

internal static class McpFileSystemDiscovery
{
    private const string ResourcePrefix = "filesystem://";

    // Answers the mount names it refused, because a shadowed mount is the one way a filesystem can
    // be perfectly valid and simply not there.
    public static IReadOnlyList<string> Mount(
        IReadOnlyList<DialledServer> servers,
        VirtualFileSystemRegistry registry,
        ILogger logger,
        TimeZoneInfo? localZone = null)
    {
        var perServer = servers
            .Select(server => (Mounts: MountsOf(server, logger, localZone), server.IsMachine))
            .ToList();

        // In the order the endpoints were dialled. A mount point already taken is a collision the
        // newcomer loses: it is shadowed, the existing mount is untouched, and the fact is logged,
        // because at the machine this looks exactly like a tunnel that opened and a mount that
        // never appeared. Outposts publish machine addresses, so the newcomer that loses is a
        // machine whose name another machine already has.
        var shadowed = new List<string>();
        foreach (var (mount, backend, isMachine) in perServer
                     .SelectMany(s => s.Mounts.Select(m => (m.Mount, m.Backend, s.IsMachine))))
        {
            // What keeps a machine apart from the deployment's mounts — never served into a sandbox
            // command, listed as a machine — reads its address, and the address is the machine's
            // own word. Which endpoints are machines is this hub's own knowledge (an outpost's
            // tunnel): a mount from one that is not at a machine address would pass for a
            // deployment mount, so it is not mounted, and is answered with the shadowed.
            if (isMachine && !OutpostMountPoint.Addresses(mount.MountPoint))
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

    // What a server says it serves: declared with its connection, or read off its resources. All that is
    // asked of a server for its mounts, while it is being reached (McpClientManager).
    public static async Task<IReadOnlyList<MountDescription>> DescribeAsync(
        McpClient client, ILogger? logger, CancellationToken ct) =>
        DeclaredMounts(client, logger) ?? await ReadResourcesAsync(client, logger, ct);

    private static IReadOnlyList<(FileSystemMount Mount, McpFileSystemBackend Backend)> MountsOf(
        DialledServer server, ILogger logger, TimeZoneInfo? localZone)
    {
        // Tool registration is per server, so the tool list is the union of every filesystem the
        // server serves; each description says which of them are its own, and one from before that
        // says nothing gets the whole list. The backends get the whole set, not just the
        // model-facing part of it: the move-out check is advertised like any other operation, and
        // the proxy asks it only of a mount that has it.
        var advertised = AdvertisedOperations(server.Tools.Select(t => t.Name));

        return
        [
            .. server.Mounts
                .Select(d => TryReadMount(d, advertised, logger))
                .OfType<DiscoveredMount>()
                .Select(d => (
                    d.Mount,
                    new McpFileSystemBackend(server.Client, d.Mount.Name, d.Operations, logger, localZone, server.Link, d.ArrivesWhole)))
        ];
    }

    // What the server declared with the connection itself: its mounts, for no further request. Null
    // for a server that declared none this agent can read — one from before the extension, or one
    // whose value is no list of mounts — which is asked for its resources as every server once was.
    // It is the server's own word exactly as its resources are, and goes through the same reading.
    private static IReadOnlyList<MountDescription>? DeclaredMounts(McpClient client, ILogger? logger)
    {
        if (client.ServerCapabilities.Extensions?.TryGetValue(FileSystemServerResource.Extension, out var declared) is not true)
        {
            return null;
        }

        if (declared is JsonElement { ValueKind: JsonValueKind.Object } extension
            && extension.TryGetProperty("mounts", out var mounts)
            && mounts.ValueKind is JsonValueKind.Array)
        {
            return
            [
                .. mounts.EnumerateArray().Select((mount, at) =>
                    new MountDescription($"{FileSystemServerResource.Extension} of {client.ServerInfo?.Name}, mount {at}", mount.GetRawText()))
            ];
        }

        logger?.LogWarning(
            "{Server} declares {Extension} with no list of mounts, so its filesystem resources are read instead",
            client.ServerInfo?.Name, FileSystemServerResource.Extension);
        return null;
    }

    private static async Task<IReadOnlyList<MountDescription>> ReadResourcesAsync(
        McpClient client, ILogger? logger, CancellationToken ct)
    {
        if (client.ServerCapabilities.Resources is null)
        {
            return [];
        }

        var resources = await client.ListResourcesAsync(cancellationToken: ct);
        var read = await Task.WhenAll(resources
            .Where(r => r.Uri.StartsWith(ResourcePrefix, StringComparison.OrdinalIgnoreCase))
            .Select(async resource =>
            {
                try
                {
                    var content = await client.ReadResourceAsync(resource.Uri, cancellationToken: ct);
                    return new MountDescription(
                        resource.Uri, string.Join("", content.Contents.OfType<TextResourceContents>().Select(c => c.Text)));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogWarning(ex, "Failed to read filesystem resource at {Uri}", resource.Uri);
                    return null;
                }
            }));

        return [.. read.OfType<MountDescription>()];
    }

    private static DiscoveredMount? TryReadMount(
        MountDescription description, IReadOnlySet<string> advertised, ILogger logger)
    {
        try
        {
            if (ReadMount(description.Json, advertised) is { } mount)
            {
                return mount;
            }

            logger.LogWarning("Invalid filesystem metadata at {Source}", description.Source);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Invalid filesystem metadata at {Source}", description.Source);
        }

        return null;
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

    // The mount a description names and the operations it serves, or null for one that names no
    // mount: the one reading of a description, whichever way it arrived. The operations are the ones
    // it publishes among those the server advertised — a published operation with no tool behind it
    // cannot be called — and the server's whole set where it publishes none, as every server did before one could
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
            AskedEachTime = metadata.AskedEachTime is { } asked
                ? new AskedEachTimePaths(asked.Writes ?? [], asked.Runs ?? [])
                : null,
            // The operation is what moves by it: a table said without one would be a condition nobody answers.
            MoveTable = operations.Contains(FileSystemOperations.MoveMatching) ? metadata.MoveTable : null,
            IsPersonal = metadata.Personal,
            EditMatching = Enum.TryParse<TextEditMatching>(metadata.EditMatching, ignoreCase: true, out var matching) && Enum.IsDefined(matching)
                ? matching
                : TextEditMatching.Unique,
            MakesDirectories = operations.Contains(FileSystemOperations.MakeDirectory),
            TakesBytes = operations.Contains($"fs_{FileSystemBackendBase.BlobWriteOperation}")
        }, operations, metadata.ArrivesWhole);
    }

    internal sealed record DiscoveredMount(FileSystemMount Mount, IReadOnlySet<string> Operations, bool ArrivesWhole);

    // A reach this agent does not know reads as none rather than refusing the mount: the mount
    // still works, and a screen that cannot place a shell does not pretend to.
    private static ShellReach? ParseShellReach(string? published) =>
        Enum.TryParse<ShellReach>(published, ignoreCase: true, out var reach) && Enum.IsDefined(reach)
            ? reach
            : null;

    private static readonly JsonSerializerOptions _metadataJson = new() { PropertyNameCaseInsensitive = true };

    // LandingTarget is not nullable: a server that predates the claim publishes no field, which
    // binds to false, and false is what a mount that never said so must mean; ArrivesWhole and Personal are the same. ShellReach is read as
    // a string for the same reason in the other direction: absent, null and unknown all mean none.
    // Operations is null where the server published none, which is not the empty list a mount
    // serving nothing would publish.
    // Union is null for a mount that keeps its mount point to itself, and one that names no pointer to
    // route by reads as none: with nothing to read, no new entry could be placed. EditMatching absent or unknown
    // reads as the disk's, the stricter: a judge of an edit then refuses more than the mount might, never less.
    private record FileSystemResourceMetadata(
        string Name, string MountPoint, string? Description, string? Workspace, bool LandingTarget,
        string? ShellReach, IReadOnlyList<string>? OccupiedNames, IReadOnlyList<string>? Operations,
        UnionMetadata? Union, AskedEachTimeMetadata? AskedEachTime, string? EditMatching, bool ArrivesWhole, bool Personal,
        string? MoveTable);

    private record AskedEachTimeMetadata(IReadOnlyList<string>? Writes, IReadOnlyList<string>? Runs);

    private record UnionMetadata(string? RouteBy, IReadOnlyList<string>? Claims, bool Fallback);
}