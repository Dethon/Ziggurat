using System.ComponentModel;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Microsoft.Extensions.AI;

namespace Domain.Tools.FileSystem;

public class VfsMoveTool(IVirtualFileSystemRegistry registry)
{
    public const string Key = "move";
    public const string Name = "move";

    public const string ToolDescription = """
        Moves and/or renames a file or directory, on one filesystem or from one to another. The destination
        is the new path itself, not the directory to put it in.
        With `patterns` it moves many at once: sourcePath is then the directory to look in, and everything there
        that matches goes into the directory destinationPath, each under its own name. One such call, never one
        per file.
        To another filesystem it is a copy and then a delete: where part of a directory cannot be carried over
        (a link, an empty directory, a file that failed) the source is kept, and the answer is "partial" with
        what stayed under entries.
        """;

    private const string WhereDescription =
        "A SQL condition, what would follow WHERE in a `query`, that says what of sourcePath moves, with `patterns` or without. "
        + "Only on a filesystem named above as having a table for it";

    // What the description adds in a session with a mount that answers `where`, which no other session is offered.
    public static string OnWhere(IEnumerable<FileSystemMount> mounts) =>
        $"`where` picks by a table instead of by name, on {Tables(mounts)} alone. Try it first as a `query` of that table.";

    public static string Tables(IEnumerable<FileSystemMount> mounts) => string.Join(" and ",
        mounts.Where(mount => mount.MoveTable is not null).Select(mount => $"{mount.MountPoint} (`{mount.MoveTable}`)"));

    [Description(ToolDescription)]
    public async Task<JsonNode> RunAsync(
        [Description("Virtual path to source file or directory")] string sourcePath,
        [Description("Virtual path to destination")] string destinationPath,
        [Description("Glob patterns, as `glob` takes them, looked for from sourcePath: what matches any of them is moved (e.g. [\"*.pdf\", \"2026-*\"])")]
        IReadOnlyList<string>? patterns = null,
        [Description(WhereDescription)] string? where = null,
        [Description("Replace a file already at the destination, or merge into a directory already there (default: false, which refuses)")] bool overwrite = false,
        [Description("Create destination parent directories if missing (default: true)")] bool createDirectories = true,
        AIFunctionArguments? arguments = null,
        CancellationToken cancellationToken = default)
    {
        if (!registry.Resolve(sourcePath).TryGetValue(out var src, out var unresolvedSource))
        {
            return unresolvedSource.ToNode();
        }

        if (!registry.Resolve(destinationPath).TryGetValue(out var dst, out var unresolvedDestination))
        {
            return unresolvedDestination.ToNode();
        }

        var (source, destination) = ToolCaller.As(src, dst, arguments);
        var request = new TransferRequest
        {
            Source = source,
            Destination = destination,
            SourcePath = sourcePath,
            DestinationPath = destinationPath,
            Intent = TransferIntent.Move,
            Overwrite = overwrite,
            CreateDirectories = createDirectories
        };
        var which = new MoveSelection(patterns ?? [], string.IsNullOrWhiteSpace(where) ? null : where);
        var result = which is { Patterns.Count: 0, Where: null }
            ? await Transfer.RunAsync(request, cancellationToken)
            : await MatchingMove.RunAsync(request, which, registry.GetMounts() ?? [], cancellationToken);
        return result.ToNode();
    }
}