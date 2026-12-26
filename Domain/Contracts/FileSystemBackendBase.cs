using System.Text.RegularExpressions;
using Domain.DTOs;
using Domain.DTOs.Channel;
using Domain.DTOs.FileSystem;
using Domain.Tools;
using Domain.Tools.FileSystem;

namespace Domain.Contracts;

// Every filesystem backend starts here: twelve of the thirteen operations already answered as
// unsupported and the move-out check answered as allowed (see it below for why that one is
// inverted), plus
// the pieces each backend used to copy — the error envelopes, the glob prologue, a guarded search
// regex and the search template. A backend overrides only what it can really do, and that override
// is the single declaration of its capability: the MCP registrar reflects over it to decide which
// fs_* tools the server advertises, so a mount cannot promise an operation it does not implement.
public abstract class FileSystemBackendBase : IFileSystemBackend
{
    public abstract string FilesystemName { get; }

    // The mount's identity, all of it derived from the one name: the address the resource is
    // published at, the path the registry mounts it under, and the name the agent addresses it by
    // cannot disagree, so there is nothing to keep in sync. Virtual for the one mount that is not a
    // branch of this tree at all — an outpost is a separate machine and is addressed as one.
    public virtual string MountPoint => "/" + FilesystemName;

    // What the model reads about the mount as a whole, beside what it reads about each operation.
    // Abstract for the same reason FilesystemName is: a reusable disk root must not carry one
    // deployment's prose, so it takes this as a constructor argument instead.
    public abstract string DescribeMount { get; }

    // This mount as one caller sees it. The operations take a path and a payload, never the request
    // that carried them, so a mount that has to know who is calling — the Home Assistant watches
    // record the agent that created them — answers a view of itself bound to that caller, and the
    // registrar asks for it once per call from the request's `_meta`. Plain data handed down, not
    // an ambient to enter; a null half is a call that carried none (a harness, a benchmark), and a
    // mount that does not care answers itself. The sandbox is the other mount that cares: an exec
    // carrying the bridge's call token runs with the other mounts served to it. Not an operation:
    // it advertises nothing.
    public virtual FileSystemBackendBase For(FileSystemCaller caller) => this;

    // The writable, persistent directory under this mount, in the backend's own coordinates, or
    // null where the mount has none — which is most of them (ADR 0025).
    //
    // One caller: an attachment lands here (ADR 0021), and a mount that declares nothing lands
    // nothing. It cannot become a constant in that caller: landing finds its mount by asking which
    // one declares IsLandingTarget (not which can execute — an exec-enabled outpost must never
    // receive attachments), so it has no way to know one image's directory layout. A mount saying
    // it for itself is what keeps that independence. Domain
    // composes the virtual path from the mount point, so a backend states its own root once.
    public virtual string? Workspace => null;

    // Whether a person's attachments may be put into this mount. Landing asks this rather than
    // asking which mount can run commands: that lookup was sufficient while the sandbox was the
    // only executing mount, and an exec-enabled outpost would otherwise start receiving somebody's
    // files onto their own machine. Two claims, deliberately separate — a mount can be somewhere
    // work is done without being somewhere a person's files belong (ADR 0025, refined).
    //
    // Default false, so a new mount receives nothing until it says so.
    public virtual bool IsLandingTarget => false;

    // Where this mount's shell runs a command, or null where it has none. Declared beside the exec
    // override rather than derived from it, because executing is not the same as having a shell:
    // /ha overrides exec for service calls. Read by the exec screen, which asks more of a command
    // headed for somebody's own machine than of one headed for the deployment's own container.
    //
    // Default null, so a new mount's exec is never screened until it says where it runs.
    public virtual ShellReach? ShellReach => null;

    // The names at the root of this mount's shell that the session's other mounts cannot be linked
    // at, because something of the shell's own is already there: those mounts are reachable from a
    // command only at /vfs/<name>. Null for a mount without a shell of its own to collide with.
    public virtual IReadOnlyList<string>? OccupiedNames => null;

    // A claim to share this mount point with other filesystems, whatever servers they live on: the
    // agent merges the members into one mount and sends each top-level entry to the member that
    // holds it, a new one by the claims (FileSystemUnion). Null, the default, keeps the mount point
    // this filesystem's alone. A member is a store of entries, so a mount that declares a
    // workspace, a shell or a landing target is refused as one.
    public virtual FileSystemUnion? Union => null;

    // How this mount's edit lays edits over a file: the disk's matching unless it says otherwise, which a mount
    // rendering a record as its file does (TextEditMatching.First). Published so a judge that is not the mount (a
    // mocked edit) refuses only what this mount's edit would.
    public virtual TextEditMatching EditMatching => TextEditMatching.Unique;

    // A caller-supplied pattern can be pathological, so every search matches under a bounded
    // timeout. Overridable because a test needs to trip it without waiting a real second.
    protected virtual TimeSpan SearchMatchTimeout => TimeSpan.FromSeconds(1);

    public virtual Task<FsResult<FsReadResult>> ReadAsync(string path, int? offset, int? limit, CancellationToken ct) =>
        Task.FromResult(Unsupported<FsReadResult>(VfsFileReadTool.Name));

    public virtual Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct) =>
        Task.FromResult(Unsupported<FsInfoResult>(VfsFileInfoTool.Name));

    public virtual Task<FsResult<FsCreateResult>> CreateAsync(string path, string content, bool overwrite,
        bool createDirectories, CancellationToken ct) =>
        Task.FromResult(Unsupported<FsCreateResult>(VfsTextCreateTool.Name));

    public virtual Task<FsResult<FsEditResult>> EditAsync(string path, IReadOnlyList<TextEdit> edits, CancellationToken ct) =>
        Task.FromResult(Unsupported<FsEditResult>(VfsTextEditTool.Name));

    public virtual Task<FsResult<FsGlobResult>> GlobAsync(string basePath, string pattern, CancellationToken ct) =>
        Task.FromResult(Unsupported<FsGlobResult>(VfsGlobFilesTool.Name));

    public virtual Task<FsResult<FsSearchResult>> SearchAsync(string query, bool regex, string? path,
        string? directoryPath, string? filePattern, int maxResults, int contextLines,
        VfsTextSearchOutputMode outputMode, CancellationToken ct) =>
        Task.FromResult(Unsupported<FsSearchResult>(VfsTextSearchTool.Name));

    public virtual Task<FsResult<FsMoveResult>> MoveAsync(string sourcePath, string destinationPath, CancellationToken ct) =>
        Task.FromResult(Unsupported<FsMoveResult>(VfsMoveTool.Name));

    public virtual Task<FsResult<FsRemoveResult>> DeleteAsync(string path, CancellationToken ct) =>
        Task.FromResult(Unsupported<FsRemoveResult>(VfsRemoveTool.Name));

    public virtual Task<FsResult<FsExecResult>> ExecAsync(string path, string command, int? timeoutSeconds, CancellationToken ct) =>
        Task.FromResult(Unsupported<FsExecResult>(VfsExecTool.Name));

    public virtual Task<FsResult<FsCopyResult>> CopyAsync(string sourcePath, string destinationPath,
        bool overwrite, bool createDirectories, CancellationToken ct) =>
        Task.FromResult(Unsupported<FsCopyResult>(VfsCopyTool.Name));

    public virtual Task<FsResult<FsQueryResult>> QueryAsync(string path, string sql, int maxRows, CancellationToken ct) =>
        Task.FromResult(Unsupported<FsQueryResult>(VfsQueryTool.Name));

    // The one operation whose override means the opposite of every other's. Elsewhere overriding
    // declares "I can do this"; here it declares "I have something to refuse", because the default
    // is to allow. A mount with no rule about what may leave it needs no code and registers no
    // tool, which is why adding this operation touched no backend but the one with a rule.
    public virtual Task<FsResult<FsMoveOutCheckResult>> MoveOutCheckAsync(string path, CancellationToken ct) =>
        Task.FromResult(FsMoveOutCheckResult.Allow(path));

    // The two byte-streaming operations are shaped as streams rather than envelopes, so an
    // unimplemented one throws instead. Nothing calls them on a backend that does not override
    // them: the registrar only advertises fs_blob_read/fs_blob_write where the override exists.
    public virtual IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksAsync(string path, CancellationToken ct) =>
        throw new NotSupportedException(UnsupportedMessage(BlobReadOperation));

    // By dropping what comes before: a stream has no seek, and the agent asks a server for a part of a file
    // by the ranged tool (ReadBlobAsync), never by this.
    public virtual async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadChunksFromAsync(
        string path, long offset, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var before = Math.Max(offset, 0);
        await foreach (var chunk in ReadChunksAsync(path, ct).WithCancellation(ct))
        {
            var dropped = (int)Math.Min(before, chunk.Length);
            before -= dropped;
            if (dropped < chunk.Length)
            {
                yield return chunk[dropped..];
            }
        }
    }

    public virtual Task<long> WriteChunksAsync(string path, IAsyncEnumerable<ReadOnlyMemory<byte>> chunks,
        bool overwrite, bool createDirectories, CancellationToken ct) =>
        throw new NotSupportedException(UnsupportedMessage(BlobWriteOperation));

    public const string BlobReadOperation = "blob_read";
    public const string BlobWriteOperation = "blob_write";

    // The two byte-streaming operations as the wire sees them: ranged rather than streamed,
    // because one MCP call carries one chunk. These are not a thirteenth and fourteenth operation
    // — capability still comes from the chunk methods above — only the shape the tools take. The
    // defaults drive the stream, and a backend with real random access overrides them.
    //
    // The read default replays the stream from the start on every call — a forward-only stream
    // has no seek — but it buffers only the requested window; the bytes outside it are counted,
    // never held, so TotalBytes and Eof stay exact.
    public virtual async Task<FsResult<FsBlobReadResult>> ReadBlobAsync(
        string path, long offset, int length, CancellationToken ct)
    {
        var window = new List<byte>();
        var from = Math.Max(offset, 0);
        var take = Math.Max(length, 0);
        long total = 0;
        try
        {
            await foreach (var chunk in ReadChunksAsync(path, ct))
            {
                var chunkStart = total;
                total += chunk.Length;
                var copyFrom = Math.Clamp(from - chunkStart, 0, chunk.Length);
                var copyTo = Math.Clamp(from + take - chunkStart, 0, chunk.Length);
                if (copyTo > copyFrom)
                {
                    window.AddRange(chunk[(int)copyFrom..(int)copyTo].ToArray());
                }
            }
        }
        catch (FileSystemOperationException refused)
        {
            // The stream has no envelope to refuse with, and this does.
            return new FsResult<FsBlobReadResult>.Err(refused.Error);
        }

        return new FsResult<FsBlobReadResult>.Ok(new FsBlobReadResult
        {
            ContentBase64 = Convert.ToBase64String(window.ToArray()),
            Eof = from + window.Count >= total,
            TotalBytes = total
        });
    }

    // The streamed default always writes from the start, so a nonzero offset cannot be honoured;
    // dropping it would corrupt every multi-chunk transfer. A backend with real random access
    // overrides this beside WriteChunksAsync.
    public virtual async Task<FsResult<FsBlobWriteResult>> WriteBlobAsync(
        string path, string contentBase64, long offset, bool overwrite, bool createDirectories, CancellationToken ct)
    {
        if (offset != 0)
        {
            return Invalid<FsBlobWriteResult>(
                $"The {FilesystemName} filesystem cannot write at a nonzero offset ({offset}): "
                + "its streamed write always starts at the beginning of the file.");
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(contentBase64);
        }
        catch (FormatException ex)
        {
            return Invalid<FsBlobWriteResult>($"contentBase64 is not valid base64: {ex.Message}");
        }

        var written = await WriteChunksAsync(path, One(bytes), overwrite, createDirectories, ct);
        return new FsResult<FsBlobWriteResult>.Ok(new FsBlobWriteResult
        {
            Path = path,
            BytesWritten = bytes.Length,
            TotalBytes = written
        });
    }

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> One(ReadOnlyMemory<byte> bytes)
    {
        await Task.CompletedTask;
        yield return bytes;
    }

    public virtual string DescribeRead => "Read a text file from this filesystem.";
    public virtual string DescribeInfo => "Get metadata for a path: exists, isDirectory, size, lastModified.";
    public virtual string DescribeCreate => "Create a file in this filesystem.";
    public virtual string DescribeEdit => "Edit a text file by applying an ordered list of replacements.";

    public virtual string DescribeGlob =>
        "List entries matching a glob pattern under basePath. `*` matches one path segment, `**` "
        + "recurses, `?` one char, `{a,b}` brace alternation. A trailing slash (e.g. `*/`) lists "
        + "directories only; otherwise files and directories both match, with directory results "
        + "marked by a trailing slash.";

    public virtual string DescribeSearch =>
        "Search file content across this filesystem. Scope with directoryPath or path (a single "
        + "file); omit both to search everything. Supports regex, filePattern, maxResults, "
        + "contextLines, and outputMode (content|filesOnly).";

    public virtual string DescribeMove => "Move or rename a file or directory within this filesystem.";
    public virtual string DescribeDelete => "Delete a file or directory from this filesystem.";
    public virtual string DescribeExec => "Run a command in this filesystem.";
    public virtual string DescribeCopy => "Copy a file or directory within this filesystem.";
    public virtual string DescribeQuery => "Answer one SQL statement over this filesystem's tables.";

    public virtual string DescribeBlobRead =>
        "Read a chunk of a file's raw bytes as base64. Returns { contentBase64, eof, totalBytes }.";

    public virtual string DescribeBlobWrite =>
        "Write a chunk of raw bytes (base64) at the given offset. offset=0 creates or truncates.";

    public virtual string DescribeMoveOutCheck =>
        "Ask whether a path may be moved off this filesystem, before a cross-filesystem move streams "
        + "anything. An ok answer allows the move; an error explains why the path cannot leave.";

    // The refusal names what this mount can do instead, because "no" on its own sends a model
    // looking for another wording of the same call. The list is the mount's own overrides, so it
    // cannot drift from the tools the server advertises.
    protected FsResult<T> Unsupported<T>(string operation) where T : class =>
        new FsResult<T>.Err(UnsupportedError(
            FilesystemName, MountPoint, operation,
            [.. FileSystemOperations.SupportedBy(GetType()).Where(o => o.Capability is not null).Select(o => o.Capability!)]));

    // The one spelling of the refusal, for a caller holding the mount rather than the backend: what a mount
    // publishes (FileSystemMount.Capabilities) is these same overrides, read off the wire.
    public static ToolErrorResult UnsupportedError(
        string filesystemName, string mountPoint, string operation, IReadOnlyList<string> supported) =>
        CapabilityError.For(
            CapabilityState.Unsupported,
            UnsupportedMessage(filesystemName, operation),
            supported.Count == 0
                ? $"Nothing on {mountPoint} can be called directly; use another mount."
                : $"{mountPoint} supports: {string.Join(", ", supported)}. Use one of those, or another mount.");

    protected static FsResult<T> NotFound<T>(string path) where T : class => FsError.NotFound<T>(path);

    protected static FsResult<T> Invalid<T>(string message) where T : class => FsError.Invalid<T>(message);

    protected static FsResult<T> ReadOnly<T>(string path) where T : class => FsError.ReadOnly<T>(path);

    protected static FsResult<T> ExecutableOnly<T>(string path, string actionName) where T : class =>
        FsError.ExecutableOnly<T>(path, actionName);

    // An action as a catalog names it, however the command spelled it. `./<action>` is the spelling
    // taught, because a real shell needs it once exec runs in the sandbox; the bare name is the one a
    // listing shows and a model reading it types. Both name one action, on every executing mount.
    protected static string WithoutDotSlash(string spelled) =>
        spelled.StartsWith("./", StringComparison.Ordinal) ? spelled[2..] : spelled;

    protected static FsResult<T> Fail<T>(string code, string message, string? hint = null)
        where T : class => FsError.Fail<T>(code, message, hint);

    // Applies the two glob conventions the tool advertises to the model and every mount must
    // honour: basePath scopes the pattern, and a trailing slash asks for directories only.
    // Candidates handed to the scope's matcher are mount-root-relative, without a leading slash.
    // A pattern that cannot be compiled (the brace-expansion cap) answers the invalid-argument
    // envelope, so no backend leaks a raw exception through fs_glob.
    protected static FsResult<GlobScope> GlobPrologue(string? basePath, string pattern) =>
        GlobScope.Create(basePath, pattern);

    protected FsResult<Regex> CompileSearchRegex(string query, bool regex) =>
        SearchRegex.Compile(query, regex, SearchMatchTimeout);

    // The search's other caller-supplied pattern, under the same bounded timeout. A backend whose
    // every node has the same one searchable file name asks this about that name; one whose file
    // names are the caller's own runs it over each of them, inside the scan below, where a timeout
    // is already the timeout envelope.
    protected FsResult<Func<string, bool>> CompileFilePattern(string? filePattern) =>
        VfsContentSearch.CompileFilePattern(filePattern, SearchMatchTimeout);

    // The scan every backend used to reimplement: walk the scoped nodes, stop at maxResults, count
    // files searched and matched, and report a truncation. `render` returns the path to report and
    // the searchable text, or null content for a node that has nothing to search (a binary blob).
    protected async Task<FsResult<FsSearchResult>> SearchNodesAsync<TNode>(
        IEnumerable<TNode> nodes,
        Func<TNode, CancellationToken, ValueTask<(string Path, string? Content)>> render,
        FsSearchScan scan,
        CancellationToken ct)
    {
        if (!CompileSearchRegex(scan.Query, scan.Regex).TryGetValue(out var matcher, out var compileError))
        {
            return new FsResult<FsSearchResult>.Err(compileError);
        }

        var results = new List<FsSearchFileResult>();
        var totalMatches = 0;
        var filesWithMatches = 0;
        var filesSearched = 0;
        var truncated = false;

        try
        {
            foreach (var node in nodes)
            {
                var (path, content) = await render(node, ct);
                if (content is null)
                {
                    continue;
                }

                if (totalMatches >= scan.MaxResults)
                {
                    truncated = true;
                    break;
                }

                filesSearched++;
                var (matches, more) = VfsContentSearch.FindMatches(
                    content.Split('\n'), matcher, scan.ContextLines, scan.MaxResults - totalMatches);
                truncated |= more;
                if (matches.Count == 0)
                {
                    continue;
                }

                filesWithMatches++;
                totalMatches += matches.Count;
                results.Add(VfsContentSearch.BuildFileResult(path, matches, scan.OutputMode));
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return new FsResult<FsSearchResult>.Err(SearchRegex.TimedOut(scan.Query));
        }

        return new FsResult<FsSearchResult>.Ok(new FsSearchResult
        {
            Query = scan.Query,
            Regex = scan.Regex,
            Path = scan.Path,
            FilesSearched = filesSearched,
            FilesWithMatches = filesWithMatches,
            TotalMatches = totalMatches,
            Truncated = truncated,
            Results = results
        });
    }

    // The glob's counterpart to the search scan's timeout guard. A caller's pattern is matched under
    // a bounded timeout there too, and every backend filters its nodes lazily inside a LINQ chain,
    // so the timeout lands while the listing is being materialized — here. Without this the search
    // path answered the timeout envelope and the glob path threw the raw exception out of the tool.
    // The catch itself is GlobRegex's, shared with the disk path, which builds its own result shape
    // and so cannot go through this helper.
    protected static FsResult<FsGlobResult> Glob(string pattern, Func<IReadOnlyList<string>> entries) =>
        GlobRegex.Guarded(pattern, () => Glob(entries()));

    protected static FsResult<FsGlobResult> Glob(IReadOnlyList<string> entries) =>
        new FsResult<FsGlobResult>.Ok(new FsGlobResult
        {
            Entries = entries,
            Truncated = false,
            Total = entries.Count
        });

    // A mount with action files marks the ones its listing returned. Asked of the materialized
    // listing, inside the same guard, so the marks are always a subset of the entries; none
    // matched leaves the field off, which is what a mount without actions answers.
    protected static FsResult<FsGlobResult> Glob(
        string pattern, Func<IReadOnlyList<string>> entries, Func<string, bool> isExecutable) =>
        GlobRegex.Guarded(pattern, () =>
        {
            var listed = entries();
            var executables = listed.Where(isExecutable).ToList();
            return new FsResult<FsGlobResult>.Ok(new FsGlobResult
            {
                Entries = listed,
                Truncated = false,
                Total = listed.Count,
                Executables = executables.Count == 0 ? null : executables
            });
        });

    private string UnsupportedMessage(string operation) => UnsupportedMessage(FilesystemName, operation);

    public static string UnsupportedMessage(string filesystemName, string operation) =>
        $"The {filesystemName} filesystem does not support '{operation}'.";
}