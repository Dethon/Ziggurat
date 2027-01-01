using Domain.DTOs.FileSystem;
using Domain.Tools.FileSystem;

namespace Domain.Contracts;

// One operation on a filesystem backend, named once in every vocabulary that has to talk about it:
// the backend method that implements it, the MCP tool a server advertises for it, the result type
// its payload deserialises to, and — for the ten the model can call directly — the domain tool's
// key and leaf name.
public sealed record FileSystemOperation
{
    public required string ToolName { get; init; }
    public required string MethodName { get; init; }
    public required Type ResultType { get; init; }

    // Whether a call can change something, so that one whose outcome nobody heard is worth checking
    // before it is made again.
    public bool Changes { get; init; }

    // Null for the two that carry bytes: they are the agent's transfer machinery, not
    // something the model calls, so they have no domain tool and appear in no capability list.
    public string? ToolKey { get; init; }
    public string? Capability { get; init; }
}

// The one list. The registrar, the payload-type table, the capability map, the session's filter set
// and the tool feature all derive from it, so a new operation cannot half-exist because one of them
// was missed. Order is the canonical display order for a mount's capability list.
public static class FileSystemOperations
{
    // The operations a backend really implements, in this list's canonical order.
    //
    // It lives here rather than with the registrar because two callers need the same answer: the
    // registrar, deciding which fs_* tools a server advertises, and the base class, telling a model
    // what a mount can do instead of what it just refused.
    public static IReadOnlyList<FileSystemOperation> SupportedBy(Type backendType) =>
        [.. All.Where(o => Overrides(backendType, o.MethodName))];

    // The backend's own declaration of what it can do. An operation it never overrode is still the
    // base's unsupported default, so there is nothing to register. Only a true override counts:
    // a `new`-shadowing method shares the name but not the base's virtual slot, and the handlers
    // dispatch through a base-typed reference, which would land on the unsupported default.
    private static bool Overrides(Type backendType, string methodName) =>
        backendType
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Any(m => m.Name == methodName
                      && m.DeclaringType != typeof(FileSystemBackendBase)
                      && m.GetBaseDefinition().DeclaringType == typeof(FileSystemBackendBase));

    public static readonly IReadOnlyList<FileSystemOperation> All =
    [
        Op("fs_read", nameof(FileSystemBackendBase.ReadAsync), typeof(FsReadResult),
            VfsFileReadTool.Key, VfsFileReadTool.Name),
        Op(Create, nameof(FileSystemBackendBase.CreateAsync), typeof(FsCreateResult),
            VfsTextCreateTool.Key, VfsTextCreateTool.Name, changes: true),
        // The same tool's, for a path that ends in a slash.
        Op(MakeDirectory, nameof(FileSystemBackendBase.MakeDirectoryAsync), typeof(FsMakeDirectoryResult), changes: true),
        Op(Edit, nameof(FileSystemBackendBase.EditAsync), typeof(FsEditResult),
            VfsTextEditTool.Key, VfsTextEditTool.Name, changes: true),
        Op("fs_glob", nameof(FileSystemBackendBase.GlobAsync), typeof(FsGlobResult),
            VfsGlobFilesTool.Key, VfsGlobFilesTool.Name),
        Op("fs_search", nameof(FileSystemBackendBase.SearchAsync), typeof(FsSearchResult),
            VfsTextSearchTool.Key, VfsTextSearchTool.Name),
        Op(Move, nameof(FileSystemBackendBase.MoveAsync), typeof(FsMoveResult),
            VfsMoveTool.Key, VfsMoveTool.Name, changes: true),
        // The same tool's, for a mount that moves many as one change (FileSystemBackendBase.MoveTable).
        Op(MoveMatching, nameof(FileSystemBackendBase.MoveMatchingAsync), typeof(FsMoveMatchingResult), changes: true),
        Op(Copy, nameof(FileSystemBackendBase.CopyAsync), typeof(FsCopyResult),
            VfsCopyTool.Key, VfsCopyTool.Name, changes: true),
        Op(Delete, nameof(FileSystemBackendBase.DeleteAsync), typeof(FsRemoveResult),
            VfsRemoveTool.Key, VfsRemoveTool.Name, changes: true),
        Op("fs_info", nameof(FileSystemBackendBase.InfoAsync), typeof(FsInfoResult),
            VfsFileInfoTool.Key, VfsFileInfoTool.Name),
        Op(Exec, nameof(FileSystemBackendBase.ExecAsync), typeof(FsExecResult),
            VfsExecTool.Key, VfsExecTool.Name, changes: true),
        Op("fs_query", nameof(FileSystemBackendBase.QueryAsync), typeof(FsQueryResult),
            VfsQueryTool.Key, VfsQueryTool.Name),
        Op("fs_blob_read", nameof(FileSystemBackendBase.ReadBlobAsync), typeof(FsBlobReadResult)),
        Op("fs_blob_write", nameof(FileSystemBackendBase.WriteBlobAsync), typeof(FsBlobWriteResult),
            changes: true),

        // Transfer machinery like the two above, so it has no tool key and no capability: the model
        // never calls it, and it appears in no mount's capability list. It is also an operation
        // whose override means the opposite of every other's — see FileSystemBackendBase.
        Op(MoveOutCheck, nameof(FileSystemBackendBase.MoveOutCheckAsync), typeof(FsMoveOutCheckResult)),

        // The agent's own as well: asked of a call its person is asked about each time, before they are.
        Op(Preview, nameof(FileSystemBackendBase.PreviewAsync), typeof(FsPreviewResult))
    ];

    // Those a mount is asked about before they are made (AskedCall).
    public const string Create = "fs_create";
    public const string MakeDirectory = "fs_make_directory";
    public const string Edit = "fs_edit";
    public const string Move = "fs_move";
    public const string MoveMatching = "fs_move_matching";
    public const string Copy = "fs_copy";
    public const string Delete = "fs_delete";
    public const string Exec = "fs_exec";

    // Named once because three places have to agree on it: the list, the registrar's wiring table
    // and the proxy, which asks whether its client advertised this one tool.
    public const string MoveOutCheck = "fs_move_out_check";
    public const string Preview = "fs_preview";

    public static readonly IReadOnlySet<string> ToolNames =
        All.Select(o => o.ToolName).ToHashSet(StringComparer.Ordinal);

    public static bool CanChange(string toolName) => All.Any(o => o.Changes && o.ToolName == toolName);

    private static FileSystemOperation Op(
        string toolName, string methodName, Type resultType, string? key = null, string? capability = null,
        bool changes = false) =>
        new()
        {
            ToolName = toolName,
            MethodName = methodName,
            ResultType = resultType,
            ToolKey = key,
            Capability = capability,
            Changes = changes
        };
}