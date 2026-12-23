using System.ComponentModel;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Microsoft.Extensions.AI;

namespace Domain.Tools.FileSystem;

public class VfsFileInfoTool(IVirtualFileSystemRegistry registry, ReadImageSupport? media = null)
{
    public const string Key = "info";
    public const string Name = "file_info";

    public const string ToolDescription = """
        Returns metadata about a path: exists, isDirectory, size (files only), and lastModified.
        Cheap existence/metadata check — use before read/edit/move/delete to avoid errors on missing paths.
        Of a video (mp4, m4v, mov, webm, mkv) also what the file says of itself: its length, its width and height as it is watched, its frames a second and whether it has sound — still cheap, whatever its size. What a file does not say is left out.
        Works for both files and directories. Never throws on missing paths; returns exists=false instead.
        """;

    [Description(ToolDescription)]
    public async Task<JsonNode> RunAsync(
        [Description("Virtual path to file or directory (e.g., /library/notes/todo.md)")]
        string path,
        AIFunctionArguments? arguments = null,
        CancellationToken cancellationToken = default)
    {
        if (!registry.Resolve(path, arguments).TryGetValue(out var resolution, out var unresolved))
        {
            return unresolved.ToNode();
        }

        var result = await resolution.Backend.InfoAsync(resolution.RelativePath, cancellationToken);
        var video = result.TryGetValue(out var stat, out _) ? await VideoAsync(path, stat, resolution, cancellationToken) : null;
        // The backend reports the path in its own coordinates — a disk root even reports the
        // container-absolute one, which the registry would refuse if reused. Echoing the virtual path
        // the caller passed keeps the result reusable as input to every other filesystem tool.
        return result.Map(info => info with { Path = path, Video = video }).ToNode();
    }

    // Beside the answer and never in its way: a mount that gives no bytes, or a file that says nothing,
    // leaves what the mount said of it.
    private async Task<FsVideoInfo?> VideoAsync(
        string path, FsInfoResult stat, FileSystemResolution resolution, CancellationToken ct)
    {
        if (media?.Videos is not { } reader || VideoFileKinds.MediaTypeFor(path) is null
            || stat is not { Exists: true, IsDirectory: not true, Executable: false, Size: > 0 and var size })
        {
            return null;
        }

        try
        {
            return await reader.DescribeAsync(
                new MediaSource(size, from => resolution.Backend.ReadChunksFromAsync(resolution.RelativePath, from, ct)), ct);
        }
        catch (Exception ex) when (ex is NotSupportedException or FileSystemOperationException)
        {
            return null;
        }
    }
}