using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Outposts;
using Microsoft.Extensions.AI;

namespace Domain.Tools.FileSystem.Bridge;

// One exec's capability: the session it serves, what that session's tools may do unasked, and
// the log of what the command changed. Paths arrive as the daemon sees them under /vfs — `/vault/
// notes/a.md` — which is the virtual path the file tools take, so nothing is translated twice.
public sealed class VfsCall
{
    private readonly IVirtualFileSystemRegistry _registry;
    private readonly ToolPermission _permission;
    private readonly Func<string, bool>? _offered;
    private readonly ConversationContext? _caller;
    private readonly IReadOnlyDictionary<string, FileSystemMount> _served;
    private readonly ConcurrentQueue<VfsChange> _changes = new();
    private readonly ConcurrentDictionary<string, byte> _truncated = new(StringComparer.Ordinal);

    // Each mount as this call's conversation sees it, made once. Whether two paths sit on one mount
    // is asked by identity (Transfer, ReplaceAsync), so a view per resolve would make every mount
    // a stranger to itself.
    private readonly ConcurrentDictionary<IFileSystemBackend, IFileSystemBackend> _views =
        new(ReferenceEqualityComparer.Instance);
    private int _revoked;

    public VfsCall(
        string token,
        IVirtualFileSystemRegistry registry,
        ToolPermission permission,
        Func<string, bool>? offered,
        IReadOnlyList<FileSystemMount> served,
        ConversationContext? caller,
        long maxFileBytes)
    {
        MaxFileBytes = maxFileBytes;
        Token = token;
        _registry = registry;
        _permission = permission;
        _offered = offered;
        _caller = caller;
        _served = served.ToDictionary(m => ServedMount.NameOf(m.MountPoint), StringComparer.OrdinalIgnoreCase);
    }

    public string Token { get; }

    // The largest file this call reads or writes through a mount (VfsBridgeSettings).
    public long MaxFileBytes { get; }

    // The names the daemon puts at /vfs/<name>, the mount identity without its slash.
    public IReadOnlyList<string> ServedNames => [.. _served.Keys.Order(StringComparer.Ordinal)];

    public bool Revoked => Volatile.Read(ref _revoked) == 1;

    // The one rule for which mounts a command sees: every mount but an outpost — a separate
    // machine, never reachable from the sandbox — and a mount with a shell of its own, the
    // sandbox being the command's own disk already. The prompt, the screen's reach and the exec
    // tool's rerouting all ask this.
    public static bool IsServed(FileSystemMount mount) =>
        !OutpostMountPoint.Addresses(mount.MountPoint) && mount.ShellReach is null;

    public IReadOnlyList<VfsChange> Changes => [.. _changes];

    // Directories whose listing the mount's walk budget cut short.
    public IReadOnlyList<string> Truncated => [.. _truncated.Keys.Order(StringComparer.Ordinal)];

    public void Revoke() => Interlocked.Exchange(ref _revoked, 1);

    internal void Record(VfsChange change) => _changes.Enqueue(change);

    public async Task<BridgeAnswer<BridgeAttr>> AttrAsync(string path, CancellationToken ct)
    {
        if (IsRoot(path) || IsMountRoot(path))
        {
            return Served(path) ? new BridgeAnswer<BridgeAttr>.Ok(new BridgeAttr(BridgeKinds.Directory, null)) : NotFound<BridgeAttr>(path);
        }

        if (Resolve<BridgeAttr>(path, VfsFileInfoTool.Name, out var resolution) is { } refused)
        {
            return refused;
        }

        var info = await resolution.Backend.InfoAsync(resolution.RelativePath, ct);
        if (!info.TryGetValue(out var value, out var error))
        {
            return error.ErrorCode == ToolError.Codes.UnsupportedOperation
                ? await AttrFromParentAsync(path, ct)
                : BridgeAnswer<BridgeAttr>.From(error);
        }

        return !value.Exists
            ? NotFound<BridgeAttr>(path)
            : new BridgeAnswer<BridgeAttr>.Ok(value switch
            {
                { IsDirectory: true } => new BridgeAttr(BridgeKinds.Directory, null),
                { Executable: true } => new BridgeAttr(BridgeKinds.Action, null),
                _ => new BridgeAttr(BridgeKinds.File, value.Size)
            });
    }

    // A file tool's own call, answered as the tool answers it, for a caller that wants the tool's result
    // rather than a syscall's: a built app's reads and writes. The same mounts as every operation here, and
    // the tool resolves its paths as this call's caller, as a turn's call does.
    public Task<JsonNode> ToolAsync(
        string path, string toolName, Func<IVirtualFileSystemRegistry, AIFunctionArguments, Task<JsonNode>> run) =>
        ToolAsync([path], toolName, run);

    // Every path the call touches is gated, a move's destination as much as its source: the tool resolves
    // each on the whole registry, which holds mounts this call does not serve (the sandbox, an outpost).
    public async Task<JsonNode> ToolAsync(
        IReadOnlyList<string> paths, string toolName, Func<IVirtualFileSystemRegistry, AIFunctionArguments, Task<JsonNode>> run)
    {
        if (Gate(paths, toolName) is { } refusal)
        {
            return refusal.ToNode();
        }

        return await run(_registry, new AIFunctionArguments
        {
            Context = new Dictionary<object, object?> { [ConversationContext.ContextKey] = _caller }
        });
    }

    // A tool's own call judged as ToolAsync judges it, and run no further: for a write that must change
    // nothing (a check's), the mounts each path resolves to, bound to this call's caller, for the caller to
    // judge what is there. Past the gate every path must resolve, and the mount the tool acts on (the first
    // path's) must offer the tool — what the tool's own call would learn from the mount only by running.
    public FsResult<IReadOnlyList<FileSystemResolution>> Admit(IReadOnlyList<string> paths, string toolName)
    {
        if (!Admitted(paths, toolName).TryGetValue(out var resolutions, out var refusal))
        {
            return new FsResult<IReadOnlyList<FileSystemResolution>>.Err(refusal);
        }

        return Unoffered(paths[0], toolName) is { } unoffered
            ? new FsResult<IReadOnlyList<FileSystemResolution>>.Err(unoffered)
            : new FsResult<IReadOnlyList<FileSystemResolution>>.Ok(resolutions);
    }

    // ActionAsync's call judged and run no further: gated on the action's directory as the run is, and the
    // action file's own path resolved there, for the caller to find the action at.
    public FsResult<FileSystemResolution> AdmitAction(string path) =>
        Admit([ParentOf(path), path], VfsExecTool.Name).TryGetValue(out var resolutions, out var refusal)
            ? new FsResult<FileSystemResolution>.Ok(resolutions[1])
            : new FsResult<FileSystemResolution>.Err(refusal);

    // The mount point a path resolves to here, or null where none is mounted.
    public string? MountPointOf(string path) =>
        _registry.Resolve(path).TryGetValue(out var resolution, out _) ? resolution.MountPoint : null;

    // A mount with no info answers by its listing, where the entry's kind is all there is to know.
    private async Task<BridgeAnswer<BridgeAttr>> AttrFromParentAsync(string path, CancellationToken ct)
    {
        var name = NameOf(path);
        var parent = ParentOf(path);
        return await ListAsync(parent.Length == 0 ? "/" : parent, ct) switch
        {
            BridgeAnswer<BridgeListing>.Ok ok when ok.Value.Entries.FirstOrDefault(e => e.Name == name) is { } entry =>
                new BridgeAnswer<BridgeAttr>.Ok(new BridgeAttr(entry.Kind, null)),
            BridgeAnswer<BridgeListing>.Refused refused => new BridgeAnswer<BridgeAttr>.Refused(refused.Errno, refused.Error),
            _ => NotFound<BridgeAttr>(path)
        };
    }

    // Every step's attr is asked at once, and the listing beside them: on prod each would have been
    // a round trip out through the home's tunnel, asked one after another by the kernel. Each step
    // passes the gate its attr would; the walk stops at the first that is not there or not allowed,
    // and lists only a directory it reached.
    public async Task<BridgeAnswer<BridgeWalk>> WalkAsync(string path, CancellationToken ct)
    {
        var names = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var steps = names.Select((_, i) => "/" + string.Join('/', names.Take(i + 1))).ToList();
        var attrs = steps.Select(step => AttrAsync(step, ct)).ToList();
        var listing = steps.Count > 0 ? ListAsync(steps[^1], ct) : null;
        await Task.WhenAll(attrs);

        var listed = listing is null ? null : await listing;

        var reached = steps.Zip(attrs, (step, attr) => (step, answer: attr.Result))
            .TakeWhile(s => s.answer is BridgeAnswer<BridgeAttr>.Ok)
            .Select(s => new BridgeWalkStep(s.step, ((BridgeAnswer<BridgeAttr>.Ok)s.answer).Value))
            .ToList();
        var listedDirectory = reached.Count == steps.Count && reached is [.., { Attr.Kind: BridgeKinds.Directory }]
            ? (listed as BridgeAnswer<BridgeListing>.Ok)?.Value
            : null;

        return new BridgeAnswer<BridgeWalk>.Ok(new BridgeWalk(reached, listedDirectory));
    }

    public async Task<BridgeAnswer<BridgeListing>> ListAsync(string path, CancellationToken ct)
    {
        if (IsRoot(path))
        {
            return new BridgeAnswer<BridgeListing>.Ok(new BridgeListing(
                [.. ServedNames.Select(n => new BridgeEntry(n, BridgeKinds.Directory))], false));
        }

        if (Resolve<BridgeListing>(path, VfsGlobFilesTool.Name, out var resolution) is { } refused)
        {
            return refused;
        }

        var glob = await resolution.Backend.GlobAsync(resolution.RelativePath, "*", ct);
        if (!glob.TryGetValue(out var value, out var error))
        {
            return BridgeAnswer<BridgeListing>.From(error);
        }

        var executables = (value.Executables ?? []).Select(NameOf).ToHashSet(StringComparer.Ordinal);
        var entries = value.Entries
            .Select(e => new BridgeEntry(
                NameOf(e),
                e.EndsWith('/') ? BridgeKinds.Directory
                : executables.Contains(NameOf(e)) ? BridgeKinds.Action
                : BridgeKinds.File))
            .Where(e => e.Name.Length > 0)
            .DistinctBy(e => e.Name, StringComparer.Ordinal)
            .ToList();
        // A filesystem sharing the mount point that did not answer may hold any name the listing
        // lacks, so the listing is a short one, never the whole directory.
        var truncated = value.Truncated || value.BudgetReached || value.Unavailable is { Count: > 0 };
        if (truncated)
        {
            _truncated.TryAdd(path.TrimEnd('/'), 0);
        }

        return new BridgeAnswer<BridgeListing>.Ok(new BridgeListing(entries, truncated));
    }

    // The whole file, up to the call's ceiling. Bytes where the mount has them — a disk root's blob
    // read — and otherwise the text the mount renders, which is what a rendered status file is. A
    // file past the ceiling is refused the moment the read passes it: what was read so far is let
    // go and the rest is never asked for.
    public async Task<BridgeAnswer<byte[]>> ReadAsync(string path, CancellationToken ct)
    {
        return Resolve<byte[]>(path, VfsFileReadTool.Name, out var resolution) is { } refused
            ? refused
            : await WholeAsync(resolution, path, MaxFileBytes, ct);
    }

    // A file whole off a mount already resolved and gated, up to `maxFileBytes`: its bytes where the mount
    // has them, else the text it renders. The bytes are the file as it is, never the text read's numbered
    // and paginated lines, so it is also what an edit is judged against without being made (MockedWrite).
    internal static async Task<BridgeAnswer<byte[]>> WholeAsync(
        FileSystemResolution resolution, string path, long maxFileBytes, CancellationToken ct)
    {
        try
        {
            using var bytes = new MemoryStream();
            await foreach (var chunk in resolution.Backend.ReadChunksAsync(resolution.RelativePath, ct))
            {
                if (bytes.Length + chunk.Length > maxFileBytes)
                {
                    return TooLarge<byte[]>(path, maxFileBytes);
                }

                bytes.Write(chunk.Span);
            }

            return new BridgeAnswer<byte[]>.Ok(bytes.ToArray());
        }
        catch (NotSupportedException)
        {
            return Within(path, maxFileBytes, await ReadTextAsync(resolution, ct));
        }
        catch (FileSystemOperationException ex) when (ex.Error.ErrorCode == ToolError.Codes.UnsupportedOperation)
        {
            return Within(path, maxFileBytes, await ReadTextAsync(resolution, ct));
        }
        catch (FileSystemOperationException ex)
        {
            return BridgeAnswer<byte[]>.From(ex.Error);
        }
    }

    // A file the command wrote, whole, as the equivalent tool call would write it: text as a create
    // with overwrite (the text tool, which applies the mount's own rules about what it authors as
    // text) on a mount that authors text at all, anything else as the blob write a copy streams
    // through, where the mount offers one.
    // `isNew` is the daemon's knowledge that nothing was at the path, which only names the change.
    public async Task<BridgeAnswer<bool>> WriteAsync(string path, byte[] content, bool isNew, CancellationToken ct)
    {
        if (content.Length > MaxFileBytes)
        {
            return WriteTooLarge(path, isNew);
        }

        var operation = isNew ? VfsChange.Operations.Create : VfsChange.Operations.Write;
        return Revoked
            ? Dropped<bool>(path, operation)
            : Logged(await WriteCoreAsync(path, content, ct), path, operation);
    }

    // A write whose content passed the ceiling. Its own call because the endpoint stops reading a
    // body there: it has no content to hand over, only a refusal for the change log.
    public BridgeAnswer<bool> WriteTooLarge(string path, bool isNew)
    {
        var operation = isNew ? VfsChange.Operations.Create : VfsChange.Operations.Write;
        return Revoked ? Dropped<bool>(path, operation) : Logged(TooLarge<bool>(path), path, operation);
    }

    // The remove tool's call. A directory goes whole: `rm -r` reaches here as the directory's one
    // delete, which on a timer is its cancel.
    public async Task<BridgeAnswer<bool>> DeleteAsync(string path, CancellationToken ct) =>
        Revoked
            ? Dropped<bool>(path, VfsChange.Operations.Delete)
            : Logged(await DeleteCoreAsync(path, ct), path, VfsChange.Operations.Delete);

    // One rename from the kernel, within a mount or across two (both sit in one FUSE filesystem
    // behind links, so `mv` between mounts arrives here whole). Onto something already there it is
    // judged as a write to that path — the spike's `sed -i` replaced a refusing file exactly this
    // way — and otherwise it is the move tool's call: the mount's own move within one mount, a
    // transfer with move intent across two, so the source is asked whether the path may leave
    // before anything is copied.
    public async Task<BridgeAnswer<bool>> RenameAsync(string from, string to, bool overwrite, CancellationToken ct)
    {
        if (Revoked)
        {
            return Dropped<bool>(from, VfsChange.Operations.Move, to);
        }

        if (Resolve<bool>(from, VfsMoveTool.Name, out var source) is { } refusedSource)
        {
            return Logged(refusedSource, from, VfsChange.Operations.Move, to);
        }

        if (Resolve<bool>(to, VfsMoveTool.Name, out var destination) is { } refusedDestination)
        {
            return Logged(refusedDestination, from, VfsChange.Operations.Move, to);
        }

        var answer = overwrite
            ? await ReplaceAsync(source, destination, from, to, ct)
            : (await Transfer.RunAsync(new TransferRequest
            {
                Source = source,
                Destination = destination,
                SourcePath = from,
                DestinationPath = to,
                Intent = TransferIntent.Move
            }, ct)).TryGetValue(out _, out var error)
                ? new BridgeAnswer<bool>.Ok(true)
                : BridgeAnswer<bool>.From(error);
        return Logged(answer, from, VfsChange.Operations.Move, to);
    }

    // An action file run from a script: the exec tool's call on the action's directory, `./<name>`
    // with the script's arguments as the words they were, so the mount's own catalog decides what it
    // means. Every held file was committed by the daemon before this arrived, so an action sees what
    // the script prepared.
    public async Task<BridgeAnswer<BridgeActionResult>> ActionAsync(string path, IReadOnlyList<string> argv, CancellationToken ct)
    {
        if (Revoked)
        {
            return Dropped<BridgeActionResult>(path, VfsChange.Operations.Action);
        }

        if (Resolve<BridgeActionResult>(ParentOf(path), VfsExecTool.Name, out var resolution) is { } refused)
        {
            return Logged(refused, path, VfsChange.Operations.Action);
        }

        var command = BareAction.Render(NameOf(path), argv);
        var answer = (await resolution.Backend.ExecAsync(resolution.RelativePath, command, null, ct)).TryGetValue(out var exec, out var error)
            ? new BridgeAnswer<BridgeActionResult>.Ok(new BridgeActionResult(exec.Stdout, exec.Stderr, exec.ExitCode))
            : BridgeAnswer<BridgeActionResult>.From(error);
        return Logged(answer, path, VfsChange.Operations.Action);
    }

    // The target takes the source's content under a write's rules, and only then does the source go.
    // Across mounts the source is first asked whether the path may leave it (ADR 0015), as the
    // transfer a move onto a new path makes would ask it — a refusal keeps both ends as they were.
    private async Task<BridgeAnswer<bool>> ReplaceAsync(
        FileSystemResolution source, FileSystemResolution destination, string from, string to, CancellationToken ct)
    {
        if (!ReferenceEquals(source.Backend, destination.Backend)
            && !(await source.Backend.MoveOutCheckAsync(source.RelativePath, ct)).TryGetValue(out _, out var refusal))
        {
            return BridgeAnswer<bool>.From(refusal);
        }

        // The source goes last, so whether a command may remove it is settled before the target is
        // touched: the gate's answer does not change in between.
        if (Resolve<bool>(from, VfsRemoveTool.Name, out _) is { } unremovable)
        {
            return unremovable;
        }

        var read = await ReadAsync(from, ct);
        if (read is not BridgeAnswer<byte[]>.Ok content)
        {
            var unread = (BridgeAnswer<byte[]>.Refused)read;
            return new BridgeAnswer<bool>.Refused(unread.Errno, unread.Error);
        }

        var written = await WriteCoreAsync(to, content.Value, ct);
        if (written is not BridgeAnswer<bool>.Ok)
        {
            return written;
        }

        // What the gate cannot know is the mount's own answer: a source it keeps is found out only
        // now, with the target already written. The move is refused, and the write that landed is
        // listed as the change it was — the list is the one record of what a command really did.
        var removed = await DeleteCoreAsync(from, ct);
        if (removed is BridgeAnswer<bool>.Refused)
        {
            Logged(written, to, VfsChange.Operations.Write);
        }

        return removed;
    }

    private async Task<BridgeAnswer<bool>> DeleteCoreAsync(string path, CancellationToken ct)
    {
        if (Resolve<bool>(path, VfsRemoveTool.Name, out var resolution) is { } refused)
        {
            return refused;
        }

        return (await resolution.Backend.DeleteAsync(resolution.RelativePath, ct)).TryGetValue(out _, out var error)
            ? new BridgeAnswer<bool>.Ok(true)
            : BridgeAnswer<bool>.From(error);
    }

    private async Task<BridgeAnswer<bool>> WriteCoreAsync(string path, byte[] content, CancellationToken ct)
    {
        var text = AuthorsText(path) ? AsText(content) : null;
        if (Resolve<bool>(path, text is null ? VfsCopyTool.Name : VfsTextCreateTool.Name, out var resolution) is { } refused)
        {
            return refused;
        }

        return text is not null
            ? (await resolution.Backend.CreateAsync(resolution.RelativePath, text, overwrite: true, createDirectories: true, ct))
                .TryGetValue(out _, out var error)
                ? new BridgeAnswer<bool>.Ok(true)
                : BridgeAnswer<bool>.From(error)
            : await WriteBytesAsync(resolution, content, ct);
    }

    private static async Task<BridgeAnswer<bool>> WriteBytesAsync(FileSystemResolution resolution, byte[] content, CancellationToken ct)
    {
        try
        {
            await resolution.Backend.WriteChunksAsync(
                resolution.RelativePath, One(content), overwrite: true, createDirectories: true, ct);
            return new BridgeAnswer<bool>.Ok(true);
        }
        catch (NotSupportedException ex)
        {
            return BridgeAnswer<bool>.From(new ToolErrorResult
            {
                ErrorCode = ToolError.Codes.UnsupportedOperation,
                Message = $"{ex.Message} Only text can be written here."
            });
        }
        catch (FileSystemOperationException ex)
        {
            return BridgeAnswer<bool>.From(ex.Error);
        }
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> One(byte[] content)
    {
        await Task.CompletedTask;
        yield return content;
    }

    // Whether the mount has a text create to hand text to. The media library has none — a subtitle
    // written there is bytes like everything else it holds — and which tool stands for the write is
    // settled before the gate asks, so it is read off the mount's operations rather than found out
    // from a refusal. A mount that published no operations is taken to author text.
    private bool AuthorsText(string path) => Offers(path, VfsTextCreateTool.Name);

    private bool Offers(string path, string toolName) =>
        !_served.TryGetValue(MountName(path), out var mount)
        || mount.Capabilities.Count == 0
        || mount.Capabilities.Contains(toolName);

    // Where the mount publishes operations without the tool's, the refusal its own call would have answered.
    private ToolErrorResult? Unoffered(string path, string toolName) =>
        Offers(path, toolName)
            ? null
            : CapabilityError.For(
                CapabilityState.Unsupported,
                $"The {_served[MountName(path)].Name} filesystem does not support '{toolName}'.",
                $"/{MountName(path)} supports: {string.Join(", ", _served[MountName(path)].Capabilities)}. Use one of those, or another mount.");

    // Text is what decodes as UTF-8 and holds no NUL: what a person would call a text file, and
    // what the text tool can carry as a string.
    private static string? AsText(byte[] content)
    {
        if (content.Contains((byte)0))
        {
            return null;
        }

        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(content);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    // Every change the command made through the mounts is recorded with the bridge's verdict,
    // because bash swallows a refusal at close and this log is all the agent will see of it.
    private BridgeAnswer<T> Logged<T>(BridgeAnswer<T> answer, string path, string operation, string? destination = null)
    {
        Record(new VfsChange
        {
            Path = path,
            Operation = operation,
            Destination = destination,
            Status = answer is BridgeAnswer<T>.Ok ? VfsChange.Statuses.Applied : VfsChange.Statuses.Refused,
            Error = (answer as BridgeAnswer<T>.Refused)?.Error?.ToNode()
        });
        return answer;
    }

    // Arrived after the command was killed or the call cancelled: never applied, and said so.
    private BridgeAnswer<T> Dropped<T>(string path, string operation, string? destination = null)
    {
        Record(new VfsChange
        {
            Path = path,
            Operation = operation,
            Destination = destination,
            Status = VfsChange.Statuses.Dropped
        });
        return new BridgeAnswer<T>.Refused(Errnos.Denied, null);
    }

    private static async Task<BridgeAnswer<byte[]>> ReadTextAsync(FileSystemResolution resolution, CancellationToken ct) =>
        (await resolution.Backend.ReadAsync(resolution.RelativePath, null, null, ct)).TryGetValue(out var text, out var error)
            ? new BridgeAnswer<byte[]>.Ok(Encoding.UTF8.GetBytes(text.Content))
            : BridgeAnswer<byte[]>.From(error);

    // The one gate every operation passes: the path names a mount this call serves, and the tool
    // the operation stands for would run unasked. A call that would put the question to a person is
    // refused instead — a syscall never waits on anyone.
    private BridgeAnswer<T>? Resolve<T>(string path, string toolName, out FileSystemResolution resolution)
    {
        resolution = null!;
        if (!Admitted([path], toolName).TryGetValue(out var resolutions, out var refusal))
        {
            return BridgeAnswer<T>.From(refusal);
        }

        resolution = resolutions[0];
        return null;
    }

    // The gate, then every path resolved as this conversation sees its mount: the operation runs on the
    // bridge's own request, where no turn is in flight to read the caller from.
    private FsResult<IReadOnlyList<FileSystemResolution>> Admitted(IReadOnlyList<string> paths, string toolName)
    {
        if (Gate(paths, toolName) is { } refusal)
        {
            return new FsResult<IReadOnlyList<FileSystemResolution>>.Err(refusal);
        }

        var resolved = paths.Select(path => _registry.Resolve(path)).ToList();
        return resolved.OfType<FsResult<FileSystemResolution>.Err>().FirstOrDefault() is { Error: var error }
            ? new FsResult<IReadOnlyList<FileSystemResolution>>.Err(error)
            : new FsResult<IReadOnlyList<FileSystemResolution>>.Ok(
                [.. resolved.Cast<FsResult<FileSystemResolution>.Ok>().Select(ok => Bound(ok.Value))]);
    }

    private FileSystemResolution Bound(FileSystemResolution resolved) =>
        resolved.Backend is ICallerBoundBackend bound
            ? resolved with { Backend = _views.GetOrAdd(resolved.Backend, _ => bound.As(_caller)) }
            : resolved;

    // Every path names a mount this call serves, and the tool the operation stands for would run unasked.
    private ToolErrorResult? Gate(IReadOnlyList<string> paths, string toolName) =>
        paths.FirstOrDefault(path => !Served(path)) is { } unserved
            ? NotFoundError(unserved)
            : Unasked(toolName);

    // Through the mounts a caller may do only what the session's own tools could, unasked: a tool the
    // agent was never given is refused too. Null where the tool would run.
    private ToolErrorResult? Unasked(string toolName)
    {
        var callable = FileSystemToolFeature.Callable(toolName);
        if (!(_offered?.Invoke(toolName) ?? true))
        {
            return ToolError.PermissionDenied(
                $"{callable} is not one of this agent's tools, so it cannot run here either.",
                "Do it with a tool the agent has, or not at all.");
        }

        return _permission.RunsUnasked(callable)
            ? null
            : ToolError.PermissionDenied(
                $"{callable} would ask the person before it ran, so it cannot run here unasked.",
                "Use the file tool itself, where the person can be asked, or whitelist it for the agent.");
    }

    private bool Served(string path) => IsRoot(path) || _served.ContainsKey(MountName(path));

    private static bool IsRoot(string path) => path.Trim('/').Length == 0;

    private static bool IsMountRoot(string path) => !path.Trim('/').Contains('/');

    private static string MountName(string path) => path.Trim('/').Split('/')[0];

    private static string NameOf(string entry) => entry.TrimEnd('/')[(entry.TrimEnd('/').LastIndexOf('/') + 1)..];

    // Everything before the last name; empty for a path at the root.
    private static string ParentOf(string path) => path.TrimEnd('/')[..path.TrimEnd('/').LastIndexOf('/')];

    private static BridgeAnswer<byte[]> Within(string path, long maxFileBytes, BridgeAnswer<byte[]> answer) =>
        answer is BridgeAnswer<byte[]>.Ok { Value.LongLength: var length } && length > maxFileBytes
            ? TooLarge<byte[]>(path, maxFileBytes)
            : answer;

    private BridgeAnswer<T> TooLarge<T>(string path) => TooLarge<T>(path, MaxFileBytes);

    private static BridgeAnswer<T> TooLarge<T>(string path, long maxFileBytes) =>
        new BridgeAnswer<T>.Refused(Errnos.TooLarge, new ToolErrorResult
        {
            ErrorCode = ToolError.Codes.InvalidArgument,
            Message = $"{path} is larger than {maxFileBytes} bytes, the most a command can read or write "
                      + "through a mount. The file tools are not bound by this."
        });

    private static BridgeAnswer<T> NotFound<T>(string path) => new BridgeAnswer<T>.Refused(Errnos.NotFound, NotFoundError(path));

    internal static ToolErrorResult NotFoundError(string path) => new()
    {
        ErrorCode = ToolError.Codes.NotFound,
        Message = $"Path not found: {path}"
    };
}