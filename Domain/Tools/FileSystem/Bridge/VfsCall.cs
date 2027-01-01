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
    private readonly Lock _settling = new();
    private int _making;
    private TaskCompletionSource? _settled;
    private readonly ConcurrentDictionary<string, byte> _truncated = new(StringComparer.Ordinal);

    // Each mount as this call's conversation sees it, made once. Whether two paths sit on one mount
    // is asked by identity (Transfer, ReplaceAsync), so a view per resolve would make every mount
    // a stranger to itself.
    private readonly ConcurrentDictionary<IFileSystemBackend, IFileSystemBackend> _views =
        new(ReferenceEqualityComparer.Instance);

    // Set where this call writes nowhere (a built app's check): every mount it resolves, and every tool it runs,
    // sees through it, after the gate has let the call through as it lets a real one.
    private readonly WriteMock? _mock;
    private int _revoked;

    public VfsCall(
        string token,
        IVirtualFileSystemRegistry registry,
        ToolPermission permission,
        Func<string, bool>? offered,
        IReadOnlyList<FileSystemMount> served,
        ConversationContext? caller,
        long maxFileBytes,
        WriteMock? mock = null)
    {
        MaxFileBytes = maxFileBytes;
        Token = token;
        _registry = registry;
        _permission = permission;
        _offered = offered;
        _caller = caller;
        _served = served.ToDictionary(m => ServedMount.NameOf(m.MountPoint), StringComparer.OrdinalIgnoreCase);
        _mock = mock;
    }

    public string Token { get; }

    // The largest file this call reads or writes through a mount (VfsBridgeSettings).
    public long MaxFileBytes { get; }

    // The names the daemon puts at /vfs/<name>, the mount identity without its slash.
    public IReadOnlyList<string> ServedNames => [.. _served.Keys.Order(StringComparer.Ordinal)];

    public bool Revoked => Volatile.Read(ref _revoked) == 1;

    // The one rule for which mounts a command sees: every mount but an outpost — a separate
    // machine, never reachable from the sandbox — a mount with a shell of its own, the
    // sandbox being the command's own disk already, and one kept from commands. The prompt,
    // the screen's reach and the exec tool's rerouting all ask this.
    public static bool IsServed(FileSystemMount mount) =>
        mount.ReachedByCommands && !OutpostMountPoint.Addresses(mount.MountPoint) && mount.ShellReach is null;

    public IReadOnlyList<VfsChange> Changes => [.. _changes];

    // Directories whose listing the mount's walk budget cut short.
    public IReadOnlyList<string> Truncated => [.. _truncated.Keys.Order(StringComparer.Ordinal)];

    public void Revoke() => Interlocked.Exchange(ref _revoked, 1);

    // Completes once no change is being made. Only worth waiting for once the call is revoked, when no
    // other can begin: each counts itself before it asks whether the call is. An action is not waited
    // for, since it may run for half an hour and a killed command's is nobody's any more.
    public Task SettledAsync(CancellationToken ct)
    {
        lock (_settling)
        {
            if (_making == 0)
            {
                return Task.CompletedTask;
            }

            _settled ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _settled.Task.WaitAsync(ct);
        }
    }

    internal void Record(VfsChange change) => _changes.Enqueue(change);

    // One change, from before its gate until it is logged.
    private readonly struct Making : IDisposable
    {
        private readonly VfsCall _call;

        public Making(VfsCall call)
        {
            _call = call;
            lock (call._settling)
            {
                call._making++;
            }
        }

        public void Dispose()
        {
            lock (_call._settling)
            {
                if (--_call._making == 0)
                {
                    _call._settled?.TrySetResult();
                    _call._settled = null;
                }
            }
        }
    }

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
    // the tool resolves its paths as this call's caller, as a turn's call does — through this call's mock where
    // it writes nowhere, its answer then the mock's.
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

        var context = new Dictionary<object, object?> { [ConversationContext.ContextKey] = _caller };
        if (_mock is not null)
        {
            context[WriteMock.ContextKey] = _mock;
        }

        return Answered(await run(_registry, new AIFunctionArguments { Context = context }));
    }

    // An answer of this call's as a caller hands it on: `mocked: true` on a success where this call writes nowhere
    // and judged a write (WriteMock.Answered), as it came otherwise.
    public JsonNode Answered(JsonNode answer) => _mock?.Answered(answer) ?? answer;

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

    private static async Task<BridgeAnswer<byte[]>> WholeAsync(
        FileSystemResolution resolution, string path, long maxFileBytes, CancellationToken ct) =>
        await WholeFile.ReadAsync(resolution, maxFileBytes, ct) switch
        {
            WholeFile.Read { Bytes: var bytes } => new BridgeAnswer<byte[]>.Ok(bytes),
            WholeFile.TooLarge => TooLarge<byte[]>(path, maxFileBytes),
            WholeFile.Refused { Error: var error } => BridgeAnswer<byte[]>.From(error),
            _ => throw new InvalidOperationException("A whole file is read, too large or refused.")
        };

    // A file the command wrote, whole, as the equivalent tool call would write it: text as a create
    // with overwrite (the text tool, which applies the mount's own rules about what it authors as
    // text) on a mount that authors text at all, anything else as the blob write a copy streams
    // through, where the mount offers one.
    // `isNew` is the daemon's knowledge that nothing was at the path, which only names the change.
    public async Task<BridgeAnswer<bool>> WriteAsync(string path, byte[] content, bool isNew, CancellationToken ct)
    {
        using var making = new Making(this);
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

    // A directory the command made and put nothing in: the create tool's call on a path that ends in a slash. One that is
    // there by now, made by what the command ran after it, is no change and no refusal.
    public async Task<BridgeAnswer<bool>> MakeDirectoryAsync(string path, CancellationToken ct)
    {
        using var making = new Making(this);
        if (Revoked)
        {
            return Dropped<bool>(path, VfsChange.Operations.MakeDirectory);
        }

        if (Resolve<bool>(path, VfsTextCreateTool.Name, out var resolution) is { } refused)
        {
            return Logged(refused, path, VfsChange.Operations.MakeDirectory);
        }

        var made = (await resolution.Backend.MakeDirectoryAsync(resolution.RelativePath, ct)).TryGetValue(out var directory, out var error)
            ? new BridgeAnswer<bool>.Ok(true) { Note = directory.Note }
            : BridgeAnswer<bool>.From(error);
        return made is BridgeAnswer<bool>.Refused { Errno: Errnos.Exists } ? made : Logged(made, path, VfsChange.Operations.MakeDirectory);
    }

    // The remove tool's call. A directory goes whole: `rm -r` reaches here as the directory's one
    // delete, which on a timer is its cancel.
    public async Task<BridgeAnswer<bool>> DeleteAsync(string path, CancellationToken ct)
    {
        using var making = new Making(this);
        return Revoked
            ? Dropped<bool>(path, VfsChange.Operations.Delete)
            : Logged(await DeleteCoreAsync(path, ct), path, VfsChange.Operations.Delete);
    }

    // One rename from the kernel, within a mount or across two (both sit in one FUSE filesystem
    // behind links, so `mv` between mounts arrives here whole). Onto something already there it is
    // judged as a write to that path — unjudged, `sed -i` replaces a refusing file exactly this
    // way — and otherwise it is the move tool's call: the mount's own move within one mount, a
    // transfer with move intent across two, so the source is asked whether the path may leave
    // before anything is copied.
    public async Task<BridgeAnswer<bool>> RenameAsync(string from, string to, bool overwrite, CancellationToken ct)
    {
        using var making = new Making(this);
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
            }, ct)).TryGetValue(out var moved, out var error)
                ? Whole(moved)
                : BridgeAnswer<bool>.From(error);
        return Logged(answer, from, VfsChange.Operations.Move, to);
    }

    // A rename is all or nothing to the command that made it: told that one which left its source behind succeeded, a
    // script goes on as if the source were gone.
    private static BridgeAnswer<bool> Whole(FsTransferResult moved) =>
        moved.Status == FsTransferResult.Ok
            ? new BridgeAnswer<bool>.Ok(true) { Note = moved.Note }
            : BridgeAnswer<bool>.From(ToolError.Result(
                ToolError.Codes.PartialSuccess,
                $"{moved.Note} Not moved: " + string.Join("; ", (moved.Entries ?? [])
                    .Where(entry => entry.Status != FsTransferResult.Ok)
                    .Take(MostNamed)
                    .Select(entry => $"{entry.Source}: {entry.Error}")),
                "Compare the two before moving it again."));

    // Enough to tell what kind of thing stayed; a directory's worth would crowd the rest out of the exec's answer.
    private const int MostNamed = 10;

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

        if (AskedEachTimeCalls.OnRun(_registry, path))
        {
            return Logged(
                BridgeAnswer<BridgeActionResult>.From(AskedEachTimeError(
                    path, "run", $"The agent's own {FileSystemToolFeature.Callable(VfsExecTool.Name)} runs it once they say yes: `path` "
                                 + $"{ParentOf(path)} and `./{NameOf(path)}` as the whole command.")),
                path, VfsChange.Operations.Action);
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

        return (await resolution.Backend.DeleteAsync(resolution.RelativePath, ct)).TryGetValue(out var removed, out var error)
            ? new BridgeAnswer<bool>.Ok(true) { Note = removed.Note }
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
    private bool AuthorsText(string path) =>
        !_served.TryGetValue(MountName(path), out var mount) || mount.Offers(VfsTextCreateTool.Name);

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
            Note = (answer as BridgeAnswer<T>.Ok)?.Note,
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

    // The one gate every operation passes: the path names a mount this call serves, and the tool
    // the operation stands for would run unasked. A call that would put the question to a person is
    // refused instead — a syscall never waits on anyone. Then the path resolved as this conversation sees
    // its mount: the operation runs on the bridge's own request, where no turn is in flight to read the
    // caller from.
    private BridgeAnswer<T>? Resolve<T>(string path, string toolName, out FileSystemResolution resolution)
    {
        resolution = null!;
        if (Gate([path], toolName) is { } refusal)
        {
            return BridgeAnswer<T>.From(refusal);
        }

        if (!_registry.Resolve(path).TryGetValue(out var resolved, out var error))
        {
            return BridgeAnswer<T>.From(error);
        }

        resolution = Bound(resolved);
        return null;
    }

    // Bound to this call's caller, then seen through its mock where it writes nowhere, so the mock reads as them.
    private FileSystemResolution Bound(FileSystemResolution resolved)
    {
        var bound = resolved.Backend is ICallerBoundBackend view
            ? resolved with { Backend = _views.GetOrAdd(resolved.Backend, _ => view.As(_caller)) }
            : resolved;
        return _mock?.Over(bound) ?? bound;
    }

    // Every path names a mount this call serves, the tool the operation stands for would run unasked, and no mount has
    // the person asked about the change each time, which no whitelist or waiver answers for. A path handed here with a
    // changing tool is one it changes: a copy is only ever asked about by where it writes.
    private ToolErrorResult? Gate(IReadOnlyList<string> paths, string toolName) =>
        paths.FirstOrDefault(path => !Served(path)) is { } unserved
            ? NotFoundError(unserved)
            : _permission.Refusal(toolName, _offered)
              ?? (AskedEachTimeCalls.Changing.Contains(toolName) && paths.FirstOrDefault(path => AskedEachTimeCalls.OnChange(_registry, path)) is { } asked
                  ? AskedEachTimeError(
                      asked, "changed", $"The agent's own {FileSystemToolFeature.Callable(toolName)} does it once they say yes.")
                  : null);

    private static ToolErrorResult AskedEachTimeError(string path, string done, string instead) =>
        ToolError.PermissionDenied($"The person is asked each time {path} is {done}, and nobody can be asked here.", instead);

    private bool Served(string path) => IsRoot(path) || _served.ContainsKey(MountName(path));

    private static bool IsRoot(string path) => path.Trim('/').Length == 0;

    private static bool IsMountRoot(string path) => !path.Trim('/').Contains('/');

    private static string MountName(string path) => path.Trim('/').Split('/')[0];

    private static string NameOf(string entry) => entry.TrimEnd('/')[(entry.TrimEnd('/').LastIndexOf('/') + 1)..];

    // Everything before the last name; empty for a path at the root.
    private static string ParentOf(string path) => path.TrimEnd('/')[..path.TrimEnd('/').LastIndexOf('/')];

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