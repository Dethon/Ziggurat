using System.Text.Json;
using Domain.Contracts;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace Infrastructure.Utils;

// The twin of AddFileSystemTools. The tools come from what the backend overrides; the mount's
// identity comes from its one name. The address the resource is published at, the name the agent
// addresses the mount by and the path it is mounted under are all derived here, so a mismatch stops
// being representable — the same guarantee the tool registrar gives for capabilities.
//
// Never hand-write a filesystem resource, the same way you never hand-write an fs_* tool.
public static class FileSystemServerResource
{
    private const string Scheme = "filesystem://";

    public static IMcpServerBuilder AddFileSystemResource<TBackend>(this IMcpServerBuilder builder)
        where TBackend : FileSystemBackendBase
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddSingleton<McpServerResource>(sp =>
        {
            var backend = sp.GetRequiredService<TBackend>();
            return McpServerResource.Create(
                () => Describe(backend, typeof(TBackend)),
                new McpServerResourceCreateOptions
                {
                    UriTemplate = Address(backend.FilesystemName),
                    Name = backend.FilesystemName,
                    Description = backend.DescribeMount,
                    MimeType = "application/json"
                });
        });

        return builder;
    }

    public static string Address(string filesystemName) => Scheme + filesystemName;

    // What McpFileSystemDiscovery reads to mount this filesystem: the name it will be addressed by,
    // the path it goes under, the prose the model gets about it, where under it a file can be
    // written and will stay written, whether a person's attachments may be put there, where its
    // shell runs a command, which names at that shell's root the other mounts cannot take, the
    // operations it serves, whether it shares its mount point with other filesystems (a union), and how its edit
    // matches (TextEditMatching). All of it comes off the backend, the workspace and the reach null for a
    // mount that declares none.
    //
    // The operations are this filesystem's own, read off the type the registrar reads the tools
    // off: a server serving several filesystems advertises the union of their tools, so the tool
    // list no longer says what any one mount can do.
    public static string Describe(FileSystemBackendBase backend) => Describe(backend, backend.GetType());

    private static string Describe(FileSystemBackendBase backend, Type backendType) =>
        JsonSerializer.Serialize(new
        {
            name = backend.FilesystemName,
            mountPoint = backend.MountPoint,
            description = backend.DescribeMount,
            workspace = backend.Workspace,
            landingTarget = backend.IsLandingTarget,
            shellReach = backend.ShellReach is { } reach ? JsonNamingPolicy.CamelCase.ConvertName(reach.ToString()) : null,
            occupiedNames = backend.OccupiedNames,
            operations = FileSystemServerTools.SupportedToolNames(backendType),
            union = backend.Union is { } union
                ? new { routeBy = union.RouteBy, claims = union.Claims, fallback = union.Fallback }
                : null,
            editMatching = JsonNamingPolicy.CamelCase.ConvertName(backend.EditMatching.ToString())
        });
}