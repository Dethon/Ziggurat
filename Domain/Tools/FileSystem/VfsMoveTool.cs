using System.ComponentModel;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Microsoft.Extensions.AI;

namespace Domain.Tools.FileSystem;

public class VfsMoveTool(IVirtualFileSystemRegistry registry)
{
    public const string Key = "move";
    public const string Name = "move";

    public const string ToolDescription = """
        Moves and/or renames a file or directory, on one filesystem or from one to another. The destination
        is the new path itself, not the directory to put it in.
        To another filesystem it is a copy and then a delete: where part of a directory cannot be carried over
        (a link, an empty directory, a file that failed) the source is kept, and the answer is "partial" with
        what stayed under entries.
        """;

    [Description(ToolDescription)]
    public async Task<JsonNode> RunAsync(
        [Description("Virtual path to source file or directory")] string sourcePath,
        [Description("Virtual path to destination")] string destinationPath,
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
        var result = await Transfer.RunAsync(
            new TransferRequest
            {
                Source = source,
                Destination = destination,
                SourcePath = sourcePath,
                DestinationPath = destinationPath,
                Intent = TransferIntent.Move,
                Overwrite = overwrite,
                CreateDirectories = createDirectories
            },
            cancellationToken);

        return result.ToNode();
    }
}