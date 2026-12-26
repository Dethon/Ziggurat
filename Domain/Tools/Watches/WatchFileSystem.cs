using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools.FileSystem;

namespace Domain.Tools.Watches;

// One keeper's watches as files, at /watchers: `<id>/watch.json`, written and read back in canonical form, with a
// read-only `status.json` beside it. A watch's file is a view of what the keeper holds, stored nowhere itself.
// Every path but a watch file refuses a write here, by name, so the model learns where writing is possible instead
// of hunting for another spelling.
//
// /watchers is a mount point other servers' watches share (a union, FileSystemUnion): each watch is a top-level
// entry, and a new one goes to the member claiming the kinds of its triggers.
public abstract class WatchFileSystem<TSpec, TWatch>(IWatchKeeper<TSpec, TWatch> keeper) : FileSystemBackendBase
    where TSpec : WatchSpec
    where TWatch : class, IKeptWatch<TSpec>
{
    private static readonly JsonSerializerOptions _indented = new() { WriteIndented = true };

    // Who is calling: a watch runs its prompts as the agent that created it, answers where it was asked, and acts
    // for the person whose write carried the delegation it keeps. The server's one instance has no caller, and the
    // registrar asks for a view per call.
    private FileSystemCaller _caller = FileSystemCaller.Nobody;

    // A shallow copy with the caller swapped, never a second construction: the copy carries every dependency the
    // mount was built with, and the keeper is shared by reference, which is the point.
    // WatchFileSystemCallerViewTests pins caller-and-nothing-else.
    public sealed override FileSystemBackendBase For(FileSystemCaller caller)
    {
        var view = (WatchFileSystem<TSpec, TWatch>)MemberwiseClone();
        view._caller = caller;
        return view;
    }

    public sealed override TextEditMatching EditMatching => TextEditMatching.First;

    public sealed override string MountPoint => Watchers.MountPoint;

    public sealed override string DescribeCreate =>
        "Creates or replaces a watch: fs_create /watchers/<descriptive-id>/watch.json with JSON "
        + "{name, triggers, conditions?, effects, once?, enabled?, deliverTo?, userId?}. Writing an "
        + "existing id with overwrite=true replaces that watch in place.";

    public sealed override string DescribeEdit =>
        "Edits a watch's /watchers/<id>/watch.json in place (threshold, effects, enabled, once); "
        + "the same watch is replaced, never a second one.";

    public sealed override string DescribeInfo => "Returns metadata for a watch path: exists and isDirectory.";

    public sealed override string DescribeGlob =>
        "Lists the watches: each is a directory `<id>/` holding `watch.json` and `status.json`. "
        + "`*` matches one path segment, `**` recurses; a trailing slash lists directories only.";

    public sealed override async Task<FsResult<FsGlobResult>> GlobAsync(string basePath, string pattern, CancellationToken ct)
    {
        if (!GlobPrologue(basePath, pattern).TryGetValue(out var scope, out var refused)
            || !(await keeper.ListAsync(_caller, ct)).TryGetValue(out var ids, out refused))
        {
            return new FsResult<FsGlobResult>.Err(refused);
        }

        return Glob(pattern, () => Entries(ids, scope));
    }

    private static IReadOnlyList<string> Entries(IReadOnlyList<string> ids, GlobScope scope)
    {
        var dirs = ids.Where(scope.Matches).Select(id => id + "/");
        var files = scope.DirsOnly
            ? []
            : ids.SelectMany(id => new[] { $"{id}/{WatchPath.WatchFileName}", $"{id}/{WatchPath.StatusFileName}" })
                .Where(scope.Matches);
        return dirs.Concat(files).OrderBy(p => p, StringComparer.Ordinal).ToList();
    }

    public sealed override async Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct)
    {
        var node = WatchPath.Parse(path);
        if (node.Kind == WatchNodeKind.Root)
        {
            return new FsResult<FsInfoResult>.Ok(new FsInfoResult { Exists = true, Path = path, IsDirectory = true });
        }

        if (!(await FindAsync(node.Id, ct)).TryGetValue(out var found, out var refused))
        {
            return new FsResult<FsInfoResult>.Err(refused);
        }

        // An id somebody else keeps out of this caller's view is said to be taken and nothing more, so the union
        // refuses another member's watch under it as this mount refuses its own (UnionFileSystem).
        return new FsResult<FsInfoResult>.Ok(found switch
        {
            WatchFound<TWatch>.Kept => new FsInfoResult { Exists = true, Path = path, IsDirectory = node.Kind == WatchNodeKind.WatchDir },
            WatchFound<TWatch>.OutOfView => new FsInfoResult { Exists = false, Path = path, Hidden = true },
            _ => new FsInfoResult { Exists = false, Path = path }
        });
    }

    public sealed override async Task<FsResult<FsReadResult>> ReadAsync(string path, int? offset, int? limit, CancellationToken ct) =>
        (await RenderAsync(path, ct)).TryGetValue(out var text, out var refused)
            ? NumberedRead.Of(path, text, offset, limit)
            : new FsResult<FsReadResult>.Err(refused);

    // The rendered file as it is, with no line numbers: what a sandbox command reads through the bridge, so `jq .`
    // parses a watch and `sed -i` on one writes back what it read.
    public sealed override async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksAsync(
        string path, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!(await RenderAsync(path, ct)).TryGetValue(out var text, out var refused))
        {
            throw new FileSystemOperationException(refused);
        }

        yield return Encoding.UTF8.GetBytes(text);
    }

    private async Task<FsResult<string>> RenderAsync(string path, CancellationToken ct)
    {
        var node = WatchPath.Parse(path);
        if (node.Kind is WatchNodeKind.WatchDir or WatchNodeKind.Root)
        {
            return Invalid<string>($"'{path}' is a directory; glob it to see its files.");
        }

        if (!(await KeptAsync(path, node.Id, ct)).TryGetValue(out var watch, out var refused))
        {
            return new FsResult<string>.Err(refused);
        }

        if (node.Kind == WatchNodeKind.WatchFile)
        {
            return new FsResult<string>.Ok(watch.Spec.ToJson());
        }

        return (await keeper.StatusAsync(_caller, watch, ct)).TryGetValue(out var status, out refused)
            ? new FsResult<string>.Ok(status.ToJsonString(_indented))
            : new FsResult<string>.Err(refused);
    }

    public sealed override async Task<FsResult<FsCreateResult>> CreateAsync(
        string path, string content, bool overwrite, bool createDirectories, CancellationToken ct)
    {
        var node = WatchPath.Parse(path);
        if (node.Kind != WatchNodeKind.WatchFile)
        {
            return RefuseWrite<FsCreateResult>(node, path, "created");
        }

        if (!WatchPath.IsValidId(node.Id))
        {
            return Invalid<FsCreateResult>(
                $"'{node.Id}' is not a valid watch id: use a descriptive slug of letters, digits, '-' and '_' (e.g. laura-sugar-high).");
        }

        if (!(await FindAsync(node.Id, ct)).TryGetValue(out var found, out var refused))
        {
            return new FsResult<FsCreateResult>.Err(refused);
        }

        // An id is one watch's whoever asks: one kept out of this caller's view is taken, whatever overwrite says,
        // and nothing more about it is said.
        if (found is WatchFound<TWatch>.OutOfView)
        {
            return Fail<FsCreateResult>(ToolError.Codes.AlreadyExists,
                $"The household already has a watch '{node.Id}' that is not this person's to see.",
                "Choose another id for this watch.");
        }

        var existing = (found as WatchFound<TWatch>.Kept)?.Watch;
        if (existing is not null && !overwrite)
        {
            return Fail<FsCreateResult>(ToolError.Codes.AlreadyExists,
                $"Watch '{node.Id}' already exists.",
                "Pass overwrite=true to replace it in place (same id, never a second watch), or fs_edit its watch.json.");
        }

        return (await WriteAsync(node.Id!, content, existing, ct)).TryGetValue(out var written, out refused)
            ? new FsResult<FsCreateResult>.Ok(new FsCreateResult
            {
                Status = existing is null ? "created" : "replaced",
                FilePath = path,
                Size = content.Length.ToString(CultureInfo.InvariantCulture),
                Lines = content.Split('\n').Length,
                Note = written.Note
            })
            : new FsResult<FsCreateResult>.Err(refused);
    }

    public sealed override async Task<FsResult<FsEditResult>> EditAsync(string path, IReadOnlyList<TextEdit> edits, CancellationToken ct)
    {
        var node = WatchPath.Parse(path);
        if (node.Kind != WatchNodeKind.WatchFile)
        {
            return RefuseWrite<FsEditResult>(node, path, "edited");
        }

        if (!(await KeptAsync(path, node.Id, ct)).TryGetValue(out var existing, out var refused)
            || !TextEdits.Apply(existing.Spec.ToJson(), edits, $"The file is rendered from {keeper.Original}, so its spelling is the mount's.")
                .TryGetValue(out var applied, out refused)
            || !(await WriteAsync(existing.Id, applied.Text, existing, ct)).TryGetValue(out var written, out refused))
        {
            return new FsResult<FsEditResult>.Err(refused);
        }

        return new FsResult<FsEditResult>.Ok(new FsEditResult
        {
            Status = "edited",
            FilePath = path,
            TotalOccurrencesReplaced = applied.Total,
            Edits = applied.Details,
            Note = written.Note
        });
    }

    public sealed override async Task<FsResult<FsRemoveResult>> DeleteAsync(string path, CancellationToken ct)
    {
        var node = WatchPath.Parse(path);
        if (node.Kind is not (WatchNodeKind.WatchDir or WatchNodeKind.WatchFile))
        {
            return RefuseWrite<FsRemoveResult>(node, path, "deleted");
        }

        if (!(await KeptAsync(path, node.Id, ct)).TryGetValue(out var existing, out var refused)
            || !(await keeper.RemoveAsync(_caller, existing, ct)).TryGetValue(out var removed, out refused))
        {
            return new FsResult<FsRemoveResult>.Err(refused);
        }

        return new FsResult<FsRemoveResult>.Ok(new FsRemoveResult
        {
            Status = "deleted", Message = removed.Message, OriginalPath = path, TrashPath = ""
        });
    }

    // Parse, settle what the file leaves out, and hand to the keeper. Its own refusal of the file comes back in its
    // own words, so the agent can fix the file in the same turn instead of leaving a watch that never fires.
    private async Task<FsResult<WatchWritten>> WriteAsync(string id, string content, TWatch? existing, CancellationToken ct)
    {
        TSpec spec;
        try
        {
            spec = keeper.Parse(content);
        }
        catch (WatchSpecException ex)
        {
            return Fail<WatchWritten>(ToolError.Codes.InvalidArgument, $"Invalid watch.json: {ex.Message}",
                $"Fix the field named and write the file again; the {keeper.Skill} skill lists the shape.");
        }

        return WatchDelegation.Resolve(spec, existing?.DeliverTo, existing?.AgentId, _caller.Conversation) is { } resolved
            ? await keeper.WriteAsync(
                _caller,
                new WatchWrite<TSpec, TWatch>(
                    id, spec with { DeliverTo = resolved.DeliverTo, UserId = spec.UserId ?? existing?.UserId }, resolved.AgentId, existing),
                ct)
            : Fail<WatchWritten>(ToolError.Codes.InvalidArgument,
                "This call carries no conversation context, so the watch has no creating agent to run its prompts.",
                "Call from an agent turn; a watch is created by the agent that will answer its fires.");
    }

    // Nothing is kept under what is no id, so nobody is asked.
    private async Task<FsResult<WatchFound<TWatch>>> FindAsync(string? id, CancellationToken ct) =>
        WatchPath.IsValidId(id)
            ? await keeper.FindAsync(_caller, id!, ct)
            : new FsResult<WatchFound<TWatch>>.Ok(new WatchFound<TWatch>.Free());

    // The watch a path is of, for a caller who may see it: anyone else's is not found, as one nobody keeps.
    private async Task<FsResult<TWatch>> KeptAsync(string path, string? id, CancellationToken ct) =>
        !(await FindAsync(id, ct)).TryGetValue(out var found, out var refused) ? new FsResult<TWatch>.Err(refused)
        : found is WatchFound<TWatch>.Kept kept ? new FsResult<TWatch>.Ok(kept.Watch)
        : NotFound<TWatch>(path);

    // A write anywhere but a watch file is refused by name, and the refusal says where writing is possible instead.
    private FsResult<T> RefuseWrite<T>(WatchNode node, string path, string verb) where T : class =>
        node.Kind == WatchNodeKind.StatusFile
            ? Fail<T>(ToolError.Codes.UnsupportedOperation,
                $"{path} is read-only: status.json is rendered from {keeper.Original}; the watch is changed through /watchers/<id>/watch.json.",
                "Write or edit the watch.json beside it instead.")
            : Fail<T>(ToolError.Codes.UnsupportedOperation,
                $"{path} cannot be {verb}: the one writable file of a watch is /watchers/<id>/watch.json.",
                "Create the watch's watch.json; to remove a watch, delete its directory.");
}