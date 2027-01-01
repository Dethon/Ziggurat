using System.ComponentModel;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs.FileSystem;
using Microsoft.Extensions.AI;

namespace Domain.Tools.FileSystem;

public class VfsTextCreateTool(IVirtualFileSystemRegistry registry)
{
    public const string Key = "create";
    public const string Name = "text_create";

    private const string CoercionNote =
        "The 'content' argument arrived as structured JSON rather than a string; its JSON text was written. Pass 'content' as a string next time.";

    public const string ToolDescription = """
        Creates a new text file, or an empty directory where the path ends in a slash.
        The file must not already exist unless overwrite is set to true.
        """;

    [Description(ToolDescription)]
    public async Task<JsonNode> RunAsync(
        [Description("Virtual path for the new file (e.g., /library/notes/new-topic.md), or for an empty directory (e.g., /library/notes/2026/)")]
        string filePath,
        [Description("Initial content for the file; empty for a directory")]
        string content,
        [Description("Overwrite if file already exists (default: false)")]
        bool overwrite = false,
        [Description("Create parent directories if they don't exist (default: true)")]
        bool createDirectories = true,
        AIFunctionArguments? arguments = null,
        CancellationToken cancellationToken = default)
    {
        if (!registry.Resolve(filePath, arguments).TryGetValue(out var resolution, out var unresolved))
        {
            return unresolved.ToNode();
        }

        // With a text, a body aimed at the directory of the one file it is for: the mount's to place or refuse.
        if (filePath.EndsWith('/') && string.IsNullOrWhiteSpace(content))
        {
            return (await resolution.Backend.MakeDirectoryAsync(resolution.RelativePath, cancellationToken))
                .Map(made => made with { Path = filePath }).ToNode();
        }

        if (ReadAs(filePath) is { } kind)
        {
            return FsError.Invalid<FsCreateResult>(
                $"'{filePath}' is the name of {kind}, which {VfsFileReadTool.Name} never reads as text: write the text under another name.").ToNode();
        }

        var result = await resolution.Backend.CreateAsync(
            resolution.RelativePath, content, overwrite, createDirectories, cancellationToken);

        // Each backend names the file it wrote in whatever spelling it uses, and two mounts disagree
        // about the same file. Echoing the caller's own path means a follow-up edit targets the file
        // this create just made — unless the backend wrote under that path: a body aimed at a
        // schedule's or a timer's directory lands in the one file it holds, and echoing the
        // directory back had a model "moving it into place" afterwards.
        var created = result.Map(create => create with { FilePath = Written(filePath, resolution, create.FilePath) });

        if (TextArg.WasCoercedArg(arguments, "content") && created.TryGetValue(out var value, out _))
        {
            return FsResultContract.ToNode(value with { Note = CoercionNote });
        }

        return created.ToNode();
    }

    // The read tells these kinds by their names and never asks the mount for their text, so text
    // written under one could not be read back.
    private static string? ReadAs(string path) =>
        ImageFileKinds.MediaTypeFor(path) is not null ? "a picture"
        : VideoFileKinds.MediaTypeFor(path) is not null ? "a video"
        : AudioFileKinds.MediaTypeFor(path) is not null ? "a recording"
        : DocumentFileKinds.MediaTypeFor(path) is not null ? "a PDF"
        : null;

    private static string Written(string callerPath, FileSystemResolution resolution, string backendPath)
    {
        var callerRelative = resolution.RelativePath.Trim('/');
        var backendRelative = backendPath.Trim('/');
        return backendRelative.Length > callerRelative.Length
               && backendRelative.StartsWith(callerRelative + "/", StringComparison.Ordinal)
            ? $"{resolution.MountPoint.TrimEnd('/')}/{backendRelative}"
            : callerPath;
    }
}