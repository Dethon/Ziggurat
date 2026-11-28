using System.Text;
using System.Text.Json.Nodes;
using Domain.Agents;
using Domain.Apps;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools.Text;
using Microsoft.Extensions.AI;

namespace Domain.Tools.FileSystem.Bridge;

// A write judged as its tool's own call would be and then made nowhere: a check's, which presses every
// button its page has and must change nothing. The caller has already passed the call's gate and resolved
// its mounts as its caller (VfsCall.Admit, AdmitAction); this judges what the target must be — what is
// there, and an edit's fit to the file as it is — reading the mount and writing nothing to it, so nothing is
// signed or delegated either. A judged write answers its tool's success shape with `mocked: true`, on the
// paths it was asked in; what only the mount knows (its own status and message words, a create at a
// directory landing in the one file it holds, a file's fields) is not judged and not claimed.
//
// Two callers: a check's page writing through the app route (AppWrite, past VfsCall.Admit), and a check's ask,
// whose model's file tools find the turn's CheckTurn on the call's own arguments and judge here what their own
// call would make (InCheckAsync, RunInCheckAsync), past every gate the approval client holds a call to.
public static class MockedWrite
{
    // A file tool's call in a check's ask, judged on the mount it resolved to and made nowhere: the mount must
    // publish the tool (what the real call would learn only by making it), then `judge` says what the target
    // must be. A write it mocked is kept on the check, for the ask's reply; a refusal is the tool's answer.
    public static async Task<JsonNode> InCheckAsync(
        CheckTurn check, IVirtualFileSystemRegistry registry, FileSystemResolution at, string toolName, AppAskWrite write,
        Func<Task<JsonNode>> judge)
    {
        if (Unoffered(ExecReach.MountAt(registry.GetMounts(), at.MountPoint), toolName) is { } unoffered)
        {
            return unoffered.ToNode();
        }

        var answer = await judge();
        if (answer["mocked"] is JsonValue mocked && mocked.TryGetValue<bool>(out var made) && made)
        {
            check.Mocked(write);
        }

        return answer;
    }

    // An exec in a check's ask: one action file run by itself (BareAction.Parse) or nothing, since a command line
    // can do anything a shell does and nothing may run for real behind the mock. The action is judged as an
    // app's run is — its mount publishes exec, an action file is at `<cwd>/<name>` — and answered as the exec
    // tool answers a run that printed nothing and ended well, at the working directory the caller named.
    public static async Task<JsonNode> RunInCheckAsync(
        CheckTurn check, IVirtualFileSystemRegistry registry, FileSystemResolution at, string path, string command,
        AIFunctionArguments? arguments, CancellationToken ct)
    {
        if (BareAction.Parse(command) is not { } action)
        {
            return NoBareAction.ToNode();
        }

        var actionPath = $"{path.TrimEnd('/')}/{action.Name}";
        if (!registry.Resolve(actionPath, arguments).TryGetValue(out var file, out var unresolved))
        {
            return unresolved.ToNode();
        }

        return await InCheckAsync(check, registry, at, VfsExecTool.Name,
            new AppAskWrite { Operation = AppReads.Operations.Run, Path = actionPath, Args = action.Args },
            async () => await RunAsync(file, actionPath, ct) is { } refused
                ? refused.ToNode()
                : Mocked(new FsExecResult
                {
                    Stdout = "", Stderr = "", ExitCode = 0, Truncated = false, TimedOut = false, DurationMs = 0, Cwd = path
                }));
    }

    // A command line in a check's ask that is no one action file run by itself.
    public static readonly ToolErrorResult NoBareAction = ToolError.PermissionDenied(
        "In a check, an app's ask runs one action file by itself or nothing: this command line is no such run, and "
        + "behind a check's mock nothing may run for real.",
        "Run one action file as `./<name> <words>`, nothing chained, piped, redirected or substituted, or answer without running it.");

    // Where the mount publishes operations without the tool's, the refusal its own call would have answered. A
    // mount publishing none (an older server) is taken to offer it, as the bridge takes it.
    public static ToolErrorResult? Unoffered(FileSystemMount? mount, string toolName) =>
        mount is null || mount.Capabilities.Count == 0 || mount.Capabilities.Contains(toolName)
            ? null
            : CapabilityError.For(
                CapabilityState.Unsupported,
                $"The {mount.Name} filesystem does not support '{toolName}'.",
                $"{mount.MountPoint} supports: {string.Join(", ", mount.Capabilities)}. Use one of those, or another mount.");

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
    public static Task<JsonNode> MoveAsync(
        FileSystemResolution source, string sourcePath, string destinationPath, CancellationToken ct) =>
        TransferAsync(source, sourcePath, destinationPath, ct);

    // A copy is judged as a move is (a check's ask may copy; a page may not): the source is there.
    public static Task<JsonNode> CopyAsync(
        FileSystemResolution source, string sourcePath, string destinationPath, CancellationToken ct) =>
        TransferAsync(source, sourcePath, destinationPath, ct);

    private static async Task<JsonNode> TransferAsync(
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