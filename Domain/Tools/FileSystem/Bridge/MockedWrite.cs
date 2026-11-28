using System.Text;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools.Text;

namespace Domain.Tools.FileSystem.Bridge;

// A write judged as its tool's own call would be and then made nowhere: a check's, which presses every
// button its page has and must change nothing. The caller has already passed the call's gate and resolved
// its mounts as its caller (VfsCall.Admit, AdmitAction); this judges what the target must be — what is
// there, and an edit's fit to the file as it is — reading the mount and writing nothing to it, so nothing is
// signed or delegated either. A judged write answers its tool's success shape with `mocked: true`, on the
// paths it was asked in; what only the mount knows (its own status and message words, a create at a
// directory landing in the one file it holds, a file's fields) is not judged and not claimed.
public static class MockedWrite
{
    // Nothing there unless the create overwrites: a name another caller holds hidden is taken too.
    public static async Task<JsonNode> CreateAsync(
        FileSystemResolution target, string filePath, string content, bool overwrite, CancellationToken ct)
    {
        if (!(await WhatIsAtAsync(target, ct)).TryGetValue(out var there, out var unreadable))
        {
            return unreadable.ToNode();
        }

        return !overwrite && (there.Exists || there.Hidden)
            ? FsError.AlreadyExists<FsCreateResult>(
                $"File already exists: {filePath}. Use the edit tool to modify existing files.").ToNode()
            : Mocked(new FsCreateResult
            {
                Status = "created",
                FilePath = filePath,
                Size = TextCreateTool.FormatFileSize(Encoding.UTF8.GetByteCount(content)),
                Lines = content.Split('\n').Length
            });
    }

    // The edits laid over the file as it is, by the disk's text edit (TextEditTool.Apply), so an old text
    // that is not there, or there twice without replaceAll, is refused as that tool refuses it. The file is
    // read whole up to `maxFileBytes` (the bridge's ceiling), as a command's read of it would be.
    public static async Task<JsonNode> EditAsync(
        FileSystemResolution target, string filePath, IReadOnlyList<TextEdit> edits, long maxFileBytes, CancellationToken ct)
    {
        if (edits.Count == 0)
        {
            return FsError.Invalid<FsEditResult>("edits must contain at least one entry.").ToNode();
        }

        switch (await VfsCall.WholeAsync(target, filePath, maxFileBytes, ct))
        {
            case BridgeAnswer<byte[]>.Refused { Error: { } error }:
                return error.ToNode();
            case BridgeAnswer<byte[]>.Ok { Value: var bytes } when Text(bytes) is { } text:
                return TextEditTool.Apply(text, edits).TryGetValue(out var applied, out var unmatched)
                    ? Mocked(new FsEditResult
                    {
                        Status = "success",
                        FilePath = filePath,
                        TotalOccurrencesReplaced = applied.TotalReplaced,
                        Edits = applied.Edits
                    })
                    : unmatched.ToNode();
            default:
                return FsError.Invalid<FsEditResult>($"{filePath} is not a text file, so it cannot be edited as text.").ToNode();
        }
    }

    // Something is there to remove; a directory goes whole, as the tool's remove takes it.
    public static async Task<JsonNode> RemoveAsync(FileSystemResolution target, string path, CancellationToken ct) =>
        await ThereAsync(target, path, ct) ?? Mocked(new FsRemoveResult
        {
            Status = "success",
            Message = "Nothing was removed: a check's writes are mocked.",
            OriginalPath = path,
            TrashPath = ""
        });

    // The source is there; that both ends resolve is the gate's (VfsCall.Admit), and what the destination
    // holds is the mount's to judge, as a native move judges it.
    public static async Task<JsonNode> MoveAsync(
        FileSystemResolution source, string sourcePath, string destinationPath, CancellationToken ct) =>
        await ThereAsync(source, sourcePath, ct) ?? Mocked(new FsTransferResult
        {
            Status = FsTransferResult.Ok,
            Source = sourcePath,
            Destination = destinationPath
        });

    // An action file is at the path (VfsCall.AdmitAction's resolution of it); null where it is. Its words are
    // the action's catalog to judge, which only running asks.
    public static async Task<ToolErrorResult?> RunAsync(FileSystemResolution action, string path, CancellationToken ct)
    {
        if (!(await WhatIsAtAsync(action, ct)).TryGetValue(out var there, out var unreadable))
        {
            return unreadable;
        }

        return there switch
        {
            { Exists: false } => VfsCall.NotFoundError(path),
            { Executable: false } => ToolError.Result(ToolError.Codes.InvalidArgument,
                $"{path} is no action file: only an action file runs.",
                "Run one of the action files its directory lists."),
            _ => null
        };
    }

    private static JsonNode Mocked<T>(T result)
    {
        var node = FsResultContract.ToNode(result);
        node["mocked"] = true;
        return node;
    }

    private static async Task<JsonNode?> ThereAsync(FileSystemResolution target, string path, CancellationToken ct) =>
        (await WhatIsAtAsync(target, ct)).TryGetValue(out var there, out var unreadable)
            ? there.Exists ? null : VfsCall.NotFoundError(path).ToNode()
            : unreadable.ToNode();

    // The mount's info, a path it answers not found for being nothing there, as much as one it answers absent.
    // A mount with no info cannot be judged, and says so in its own envelope (a proxied mount without fs_info
    // answers the call unknown), so a check is refused there where the real write might not be.
    private static async Task<FsResult<FsInfoResult>> WhatIsAtAsync(FileSystemResolution target, CancellationToken ct)
    {
        var info = await target.Backend.InfoAsync(target.RelativePath, ct);
        return info is FsResult<FsInfoResult>.Err { Error.ErrorCode: ToolError.Codes.NotFound }
            ? new FsResult<FsInfoResult>.Ok(new FsInfoResult { Exists = false, Path = target.RelativePath })
            : info;
    }

    private static string? Text(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}