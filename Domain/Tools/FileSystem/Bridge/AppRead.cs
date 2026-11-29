using System.Text.Json.Nodes;
using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Microsoft.Extensions.AI;

namespace Domain.Tools.FileSystem.Bridge;

// One read of a built app's, through the bridge's meaning layer: the third adapter over VfsCall, beside
// the file tools and the sandbox's FUSE daemon. Each operation is the file tool's own call, answered with
// the tool's result shape on virtual paths, and allowed only where the call would run unasked (VfsCall).
// An app reads only the mount points it is granted (`reads`: its manifest's, no more than an owner
// approved while the household shares it), and nothing reachable here changes anything: a write is
// AppWrite's, and every other operation is refused with the permission envelope.
// `offline`: the household's own servers the agent names that this build did not reach.
public sealed class AppRead(VfsCall call, IReadOnlyList<string> reads, IReadOnlyList<string> offline)
{
    public async Task<AppCallAnswer> RunAsync(string operation, JsonObject arguments, CancellationToken ct)
    {
        if (!AppCalls.Operations.IsRead(operation))
        {
            return AppCallAnswer.Refused(AppRefusals.NoOperation(operation));
        }

        // Only reading the arguments is the caller's to get wrong, and every way of getting them wrong is an
        // ArgumentException; a fault past them is the fault it is.
        Planned read;
        try
        {
            read = Plan(operation, arguments, ct);
        }
        catch (ArgumentException ex)
        {
            return AppCallAnswer.Refused(ToolError.Result(ToolError.CodeFor(ex), ex.Message));
        }

        return Outside(read.Path) is { } refusal ? AppCallAnswer.Refused(refusal) : await read.Run();
    }

    // The path an operation reads, by the argument the tool takes it in, and the tool's own call on it.
    private Planned Plan(string operation, JsonObject arguments, CancellationToken ct)
    {
        switch (operation)
        {
            case AppCalls.Operations.Read:
                {
                    var path = AppArguments.Required(arguments, AppCalls.Arguments.FilePath);
                    var (offset, limit) = (AppArguments.Number(arguments, AppCalls.Arguments.Offset), AppArguments.Number(arguments, AppCalls.Arguments.Limit));
                    return Tool(path, VfsFileReadTool.Name,
                        (registry, caller) => new VfsFileReadTool(registry).RunAsync(path, offset, limit, caller, ct));
                }
            case AppCalls.Operations.Glob:
                {
                    var path = AppArguments.Required(arguments, AppCalls.Arguments.BasePath);
                    var pattern = AppArguments.Required(arguments, AppCalls.Arguments.Pattern);
                    return Tool(path, VfsGlobFilesTool.Name,
                        (registry, caller) => new VfsGlobFilesTool(registry).RunAsync(path, pattern, caller, ct));
                }
            case AppCalls.Operations.Info:
                {
                    var path = AppArguments.Required(arguments, AppCalls.Arguments.Path);
                    return Tool(path, VfsFileInfoTool.Name, (registry, caller) => new VfsFileInfoTool(registry).RunAsync(path, caller, ct));
                }
            case AppCalls.Operations.Search:
                {
                    // One file where the read names one, as the tool prefers it, else a directory.
                    var query = AppArguments.Required(arguments, AppCalls.Arguments.Query);
                    var filePath = AppArguments.Text(arguments, AppCalls.Arguments.FilePath);
                    var directoryPath = AppArguments.Text(arguments, AppCalls.Arguments.DirectoryPath);
                    var path = filePath ?? directoryPath ?? throw new ArgumentException("filePath or directoryPath is required.");
                    var regex = AppArguments.Flag(arguments, AppCalls.Arguments.Regex) ?? false;
                    var filePattern = AppArguments.Text(arguments, AppCalls.Arguments.FilePattern);
                    var maxResults = AppArguments.Number(arguments, AppCalls.Arguments.MaxResults) ?? 50;
                    var contextLines = AppArguments.Number(arguments, AppCalls.Arguments.ContextLines) ?? 1;
                    var outputMode = AppArguments.Text(arguments, AppCalls.Arguments.OutputMode) is { } mode
                        ? Enum.Parse<VfsTextSearchOutputMode>(mode, ignoreCase: true)
                        : VfsTextSearchOutputMode.Content;
                    return Tool(path, VfsTextSearchTool.Name, (registry, caller) => new VfsTextSearchTool(registry).RunAsync(
                        query, regex, filePath, directoryPath, filePattern, maxResults, contextLines, outputMode, caller, ct));
                }
            case AppCalls.Operations.Query:
                {
                    var path = AppArguments.Required(arguments, AppCalls.Arguments.Path);
                    var sql = AppArguments.Required(arguments, AppCalls.Arguments.Sql);
                    var maxRows = AppArguments.Number(arguments, AppCalls.Arguments.MaxRows) ?? VfsQueryTool.DefaultMaxRows;
                    return Tool(path, VfsQueryTool.Name,
                        (registry, caller) => new VfsQueryTool(registry).RunAsync(path, sql, maxRows, caller, ct));
                }
            default:
                {
                    // The bridge's own read: the bytes where the mount has them, its rendered text where it has
                    // none, refused the moment it passes the call's ceiling.
                    var path = AppArguments.Required(arguments, AppCalls.Arguments.Path);
                    return new Planned(path, async () => await call.ReadAsync(path, ct) switch
                    {
                        BridgeAnswer<byte[]>.Ok ok => new AppCallAnswer.Bytes(ok.Value),
                        BridgeAnswer<byte[]>.Refused { Error: { } error } => AppCallAnswer.Refused(error),
                        _ => throw new InvalidOperationException("A refused read carries its envelope.")
                    });
                }
        }
    }

    private Planned Tool(string path, string toolName, Func<IVirtualFileSystemRegistry, AIFunctionArguments, Task<JsonNode>> run) =>
        new(path, async () => AppCallAnswer.Of(await call.ToolAsync(path, toolName, run)));

    private sealed record Planned(string Path, Func<Task<AppCallAnswer>> Run);

    // The mount a path resolves to, or for a path nothing is mounted at, the mount point it names.
    private ToolErrorResult? Outside(string path)
    {
        var mountPoint = call.MountPointOf(path) ?? AppRefusals.MountPointNamed(path);
        return !reads.Contains(mountPoint, StringComparer.Ordinal)
            ? ToolError.PermissionDenied(
                $"{path} is outside what this app reads: it is granted {(reads.Count == 0 ? "no reads" : string.Join(", ", reads))}.",
                "Name the mount point in the manifest's reads and publish the app again. While the household shares the app as a "
                + "space, a read beyond what an owner approved waits on an owner approving it on the spaces page.")
            : AppRefusals.Unmounted(call, path, offline, "Read again once it is back; nothing was read.");
    }
}

// What a read answers: the tool's result (a value or its envelope), or a file's bytes.
public abstract record AppCallAnswer
{
    private AppCallAnswer() { }

    public sealed record Json(JsonNode Node) : AppCallAnswer
    {
        public bool IsRefusal => Node is JsonObject { } result && result["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var value) && !value;
    }

    public sealed record Bytes(byte[] Content) : AppCallAnswer;

    public static AppCallAnswer Of(JsonNode node) => new Json(node);

    public static AppCallAnswer Refused(ToolErrorResult error) => new Json(error.ToNode());
}