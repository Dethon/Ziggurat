using Domain.Channels;
using Domain.Contracts;
using Domain.DTOs;
using Domain.DTOs.FileSystem;
using Domain.Tools.Config;
using Domain.Tools.FileSystem.Bridge;

namespace Domain.Tools.Files;

// A text disk root that can also run commands. Exec is the one thing the sandbox has and the vault
// does not, so it is the one method this adds — and the only reason /sandbox advertises fs_exec.
public class SandboxFileSystem(
    string filesystemName,
    string mountDescription,
    IFileSystemClient client,
    LibraryPathConfig root,
    ICommandRunner runner,
    SandboxDirectories directories,
    ArrivingFiles arriving)
    : TextDiskFileSystem(filesystemName, mountDescription, client, root, allowedExtensions: null, arriving)
{
    // The volumes are the writable, persistent places in the container; everything else is root-owned
    // or reset with it. Each arrives as the container path the server is configured with and is
    // published relative to the configured root, because every path the backend takes is relative to
    // that root. One the root does not contain, or one equal to it, which would publish the mount
    // root ADR 0025 exists to remove, is a configuration error, refused before the server can land
    // anything.
    //
    // The workspace is one name for everybody and a directory of its own for each conversation: what
    // the mount publishes is the name, and the view of one caller (For) is what reaches the directory.
    private readonly string _workspace = Under(root.BaseLibraryPath, directories.Workspace, nameof(directories.Workspace));
    private readonly string _shared = Under(root.BaseLibraryPath, directories.Home, nameof(directories.Home));
    private readonly string[] _kept =
    [
        Under(root.BaseLibraryPath, directories.Workspaces, nameof(directories.Workspaces)),
        Under(root.BaseLibraryPath, directories.Tmp, nameof(directories.Tmp)),
        Under(root.BaseLibraryPath, directories.Tmps, nameof(directories.Tmps))
    ];

    // Where commands write, so where what its mode closes is theirs to open.
    private readonly PathJail[] _commandsOwn =
        [new(directories.Home), new(directories.Workspaces), new(directories.Tmps)];

    public override string Workspace => _workspace;

    // The home every conversation of the household reads and writes.
    public string Shared => _shared;

    // The sandbox is where a person's attachments belong: a container that is part of the
    // deployment, whose volume nobody else owns. Every other mount declares the default.
    public override bool IsLandingTarget => true;

    // Everything at the container's root but the links the launcher made into /vfs: a mount named
    // like one of these — `etc`, `home`, or `sandbox`, this mount's own alias of the root — is
    // served to a command only at /vfs/<name>. Read once: the image's root does not change under a
    // running server.
    private readonly Lazy<IReadOnlyList<string>> _occupied = OccupiedOnceAsked(root.BaseLibraryPath);

    // The path, not the parameter: a lambda here would keep the root in this class as well as in the base
    // it is handed to.
    private static Lazy<IReadOnlyList<string>> OccupiedOnceAsked(string rootPath) => new(() => Occupied(rootPath));

    private readonly IFileSystemClient _client = client;
    private readonly LibraryPathConfig _root = root;

    public override IReadOnlyList<string>? OccupiedNames => _occupied.Value;

    private static IReadOnlyList<string> Occupied(string containerRoot)
    {
        try
        {
            return
            [
                .. Directory.EnumerateFileSystemEntries(containerRoot)
                    .Where(entry => new FileInfo(entry).LinkTarget is not { } target
                                    || !target.StartsWith($"{ServedMount.Root}/", StringComparison.Ordinal))
                    .Select(entry => Path.GetFileName(entry))
                    .Order(StringComparer.Ordinal)
            ];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // A container that is part of the deployment: what a command breaks here, a restart repairs.
    public override ShellReach? ShellReach => DTOs.ShellReach.Contained;

    private static string Under(string containerRoot, string directory, string setting)
    {
        var relative = Path.GetRelativePath(containerRoot, directory).Replace('\\', '/');
        return relative is "." or ".." || relative.StartsWith("../", StringComparison.Ordinal)
               || Path.IsPathRooted(relative)
            ? throw new ArgumentException(
                $"{setting} '{directory}' does not sit under ContainerRoot '{containerRoot}', "
                + "so it has no path on this mount.",
                nameof(directories))
            : relative;
    }

    public override string DescribeExec =>
        "Execute a bash command (`bash -lc <command>`) inside the sandbox container. The path "
        + "argument is a path under the sandbox root that becomes the CWD; empty string or \".\" "
        + "is the root itself. Inside the command, a mount-prefixed path and the container's own "
        + "path name the same file. The reported cwd is relative to the sandbox root. A stream "
        + "over the configured cap keeps its start and its end. On timeout the process tree is killed. Non-zero exit "
        + "codes are returned in the result, not as errors. Where the call carries the agent's "
        + "bridge, the calling session's other mounts are served at /vfs/<name>, linked at /<name> "
        + "wherever the image leaves the name free.";

    // The conversation this caller's call serves, the workspace it works in (its own, or for a fire
    // the one its schedule or watch was written in), and the token its exec carries if
    // the agent minted one; the server's own instance has neither, and the registrar asks for a view
    // per call.
    private CommandSession? _session;
    private ConversationDirectories? _own;
    private VfsBridgeGrant? _bridge;

    // A shallow copy with the caller's own swapped in, so the view keeps every dependency the mount
    // was built with, as WatchFileSystem's caller view does. Each conversation's files and commands
    // are its own, so a call that names none has nowhere to act and gets no view: thrown as the
    // refusal the registrar answers every file tool with, rather than served from a place all such
    // calls would share.
    public override FileSystemBackendBase For(FileSystemCaller caller)
    {
        var view = (SandboxFileSystem)MemberwiseClone();
        view._session = CommandSession.TryOf(caller.Conversation) ?? throw new FileSystemOperationException(NoConversation);
        view._own = new ConversationDirectories(_jail, directories, view._session);
        view._bridge = caller.Bridge;
        return view;
    }

    public static readonly ToolErrorResult NoConversation = ToolError.Result(
        ToolError.Codes.InvalidArgument,
        "This call names no conversation, and the sandbox keeps each conversation's files and commands apart, "
        + "so there is nowhere for it to act.");

    private ToolErrorResult AnothersWorkspace => ToolError.Result(
        ToolError.Codes.InvalidArgument,
        $"This path leads into another conversation's own files, or holds them. Yours are in {MountPoint}/{_workspace}; what "
        + $"conversations share is in {MountPoint}/{_shared}.");

    private readonly PathJail _jail = new(root.BaseLibraryPath);

    // Every file operation, as one caller: its paths rewritten to where they are on disk and judged
    // there, and what the tools answer said back in the caller's spelling. The file tools run in the
    // server, which is every conversation's, so nothing but this keeps one conversation's files from
    // another's tools (SandboxWorkspaceTests holds that no operation is served past it).
    private async Task<FsResult<T>> Within<T>(
        string[] paths, Func<string[], Task<FsResult<T>>> act, Func<ConversationDirectories, T, T> spell) where T : class =>
        Reach(paths, out var onDisk) is { } refused
            ? new FsResult<T>.Err(refused)
            : await act(onDisk) switch
            {
                FsResult<T>.Ok ok => new FsResult<T>.Ok(spell(_own!, ok.Value)),
                FsResult<T>.Err failed when Explained(failed.Error, paths, onDisk) is var error => new FsResult<T>.Err(error with
                {
                    Message = _own!.Spelled(error.Message),
                    Hint = error.Hint is { } hint ? _own.Spelled(hint) : null
                }),
                _ => throw new InvalidOperationException("Unreachable FsResult variant.")
            };

    // What a command keeps to its own user, as a chmod 600, mkstemp and mkdtemp do, is closed to the file tools, which
    // run as the server's. The disk does not say so: of the file it says that access is denied, and of what is in such a
    // directory that nothing is there, while a command goes on reading both.
    private ToolErrorResult Explained(ToolErrorResult failed, string[] paths, string[] onDisk) => failed.ErrorCode switch
    {
        ToolError.Codes.PermissionDenied when onDisk.Select(at => WhyClosed(at, itself: true)).OfType<string>().FirstOrDefault() is { } why =>
            failed with { Hint = $"{failed.Hint} {why}".TrimStart() },
        ToolError.Codes.NotFound =>
            paths.Zip(onDisk, (path, at) => Closed(path, at, itself: false)).FirstOrDefault(closed => closed is not null) ?? failed,
        _ => failed
    };

    // Nothing there is an answer to some, and not a failure to explain: of a place closed to the server it is a wrong one.
    private FsResult<T> UnlessClosed<T>(FsResult<T> result, Func<T, bool> nothing, string path, string onDisk) where T : class =>
        result is FsResult<T>.Ok { Value: var value } && nothing(value) && Closed(path, onDisk, itself: true) is { } closed
            ? new FsResult<T>.Err(closed)
            : result;

    private ToolErrorResult? Closed(string path, string onDisk, bool itself) => WhyClosed(onDisk, itself) is { } why
        ? ToolError.Result(ToolError.Codes.PermissionDenied, $"'{path}' could not be reached.", why)
        : null;

    // The first thing whose mode keeps the server out: a directory on the way to a place, or the place itself.
    private string? WhyClosed(string onDisk, bool itself)
    {
        if (PathJail.LandingOf(_jail.Combine(onDisk)) is not { } place)
        {
            return null;
        }

        var (closed, mode, _) = WayTo(place)
            .Where(step => Path.GetDirectoryName(step) is { } parent && _commandsOwn.Any(own => own.PhysicallyContains(parent)))
            .Select(step => (Step: step, Mode: new FileInfo(step).UnixFileMode,
                Needed: step != place ? UnixFileMode.GroupExecute : itself ? UnixFileMode.GroupRead : UnixFileMode.None))
            .FirstOrDefault(step => !step.Mode.HasFlag(step.Needed));
        if (closed is null)
        {
            return null;
        }

        var whose = closed == place ? "Its mode" : $"The mode of the directory '{Path.GetFileName(closed)}' on the way to it";
        var opens = Directory.Exists(closed) ? "g+rx" : "g+r";
        return $"{whose} ({Convert.ToString((int)mode & 0b111_111_111, 8)}) opens it only to the user commands run as, and "
               + $"the file tools run as another. `chmod {opens}` on it in a command opens it to them.";
    }

    private static IEnumerable<string> WayTo(string place) =>
        Path.GetDirectoryName(place) is { } parent ? WayTo(parent).Append(place) : [place];

    private ToolErrorResult? Reach(string[] paths, out string[] onDisk)
    {
        onDisk = [];
        if (_own is not { } own)
        {
            return NoConversation;
        }

        onDisk = [.. paths.Select(own.OnDisk)];
        if (!onDisk.All(own.Admits))
        {
            return AnothersWorkspace;
        }

        // The directory is made by whichever reaches it first, a file tool or a command's launcher,
        // and named to the runner like any write: the server made it, and a command must own its home.
        onDisk.Select(own.Holding).OfType<ConversationDirectory>().Distinct()
            .Where(reached => !Directory.Exists(reached.Directory)).ToList()
            .ForEach(reached =>
            {
                CreateOwn(reached.Directory);
                runner.Wrote(reached.Directory);
            });

        return null;
    }

    // Group-writable and setgid, as the launcher keeps every directory a command and the server share.
    private static void CreateOwn(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
            return;
        }

        Directory.CreateDirectory(directory,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.SetGroup);
    }

    public override Task<FsResult<FsReadResult>> ReadAsync(string path, int? offset, int? limit, CancellationToken ct) =>
        Within([path], on => base.ReadAsync(on[0], offset, limit, ct), (own, r) => r with { FilePath = own.Spelled(r.FilePath) });

    public override Task<FsResult<FsInfoResult>> InfoAsync(string path, CancellationToken ct) =>
        Within([path], async on => UnlessClosed(await base.InfoAsync(on[0], ct), r => !r.Exists, path, on[0]),
            (own, r) => r with { Path = own.Spelled(r.Path) });

    // Every write names what it made to the runner, which hands it to the command's user before the
    // next command: the server writes as a user of its own, and a command must be able to chmod a
    // script a file tool wrote. The destination for a copy or a move — that is what is new.
    public override Task<FsResult<FsCreateResult>> CreateAsync(string path, string content, bool overwrite,
        bool createDirectories, CancellationToken ct) =>
        Within([path], async on => Wrote(await base.CreateAsync(on[0], content, overwrite, createDirectories, ct), on[0]),
            (own, r) => r with { FilePath = own.Spelled(r.FilePath) });

    public override Task<FsResult<FsMakeDirectoryResult>> MakeDirectoryAsync(string path, CancellationToken ct) =>
        Within([path], async on => Wrote(await base.MakeDirectoryAsync(on[0], ct), on[0]), (own, r) => r with { Path = own.Spelled(r.Path) });

    public override Task<FsResult<FsEditResult>> EditAsync(string path, IReadOnlyList<TextEdit> edits, CancellationToken ct) =>
        Within([path], async on => Wrote(await base.EditAsync(on[0], edits, ct), on[0]),
            (own, r) => r with { FilePath = own.Spelled(r.FilePath) });

    // A walk from above the workspaces reports none of them: the deployment's cannot be listed at
    // all, and this is the same answer where one can. The caller's own is walked from its name.
    public override Task<FsResult<FsGlobResult>> GlobAsync(string basePath, string pattern, CancellationToken ct) =>
        Within([_own?.BaseOnDisk(basePath) ?? basePath],
            async on => UnlessClosed(await base.GlobAsync(on[0], _own!.PatternOnDisk(pattern), ct), r => r.Total == 0, basePath, on[0]).Map(r =>
            {
                var entries = r.Entries.Where(Reported(on[0])).ToArray();
                return r with
                {
                    Entries = entries,
                    Total = r.Total - (r.Entries.Count - entries.Length),
                    Links = r.Links?.Where(Reported(on[0])).ToList()
                };
            }),
            (own, r) => r with { Entries = [.. r.Entries.Select(own.Spelled)], Links = r.Links?.Select(own.Spelled).ToList() });

    public override Task<FsResult<FsSearchResult>> SearchAsync(string query, bool regex, string? path,
        string? directoryPath, string? filePattern, int maxResults, int contextLines,
        VfsTextSearchOutputMode outputMode, CancellationToken ct) =>
        Within([path ?? "", directoryPath ?? ""],
            async on => UnlessClosed(await base.SearchAsync(query, regex, path is null ? null : on[0],
                directoryPath is null ? null : on[1], filePattern, maxResults, contextLines, outputMode, ct),
                r => r.TotalMatches == 0, path ?? directoryPath ?? "", path is null ? on[1] : on[0]).Map(r =>
            {
                var reported = Reported(path is null ? on[1] : on[0]);
                var kept = r.Results.Where(f => reported(f.File)).ToList();
                return r with
                {
                    FilesWithMatches = r.FilesWithMatches - (r.Results.Count - kept.Count),
                    TotalMatches = r.TotalMatches - r.Results.Except(kept).Sum(f => f.MatchCount ?? f.Matches?.Count ?? 0),
                    Results = kept
                };
            }),
            (own, r) => r with
            {
                Path = own.Spelled(r.Path),
                Results = [.. r.Results.Select(f => f with { File = own.Spelled(f.File) })]
            });

    // What a walk from `from` may report: everything, where it began in one of the caller's own
    // directories, and otherwise nothing kept for a conversation nor anything the server itself has
    // at a name every caller means its own by.
    private Func<string, bool> Reported(string from) =>
        _own!.Holding(from) is not null ? _ => true : found => !_own.IsHidden(found);

    public override Task<FsResult<FsMoveResult>> MoveAsync(string sourcePath, string destinationPath, bool overwrite, bool createDirectories, CancellationToken ct) =>
        Within([sourcePath, destinationPath],
            on => Task.FromResult(Transfer(on, PathJail.EntryAt, (from, to) => DiskTransfer.Move(from, to, overwrite, createDirectories))),
            (own, r) => r with { Source = own.Spelled(r.Source), Destination = own.Spelled(r.Destination) });

    // What a conversation removes from its workspace stays in it: the home's trash is everybody's.
    public override Task<FsResult<FsRemoveResult>> DeleteAsync(string path, CancellationToken ct) =>
        Within([path],
            on => PathJail.EntryAt(_jail.Combine(on[0])) is { } entry && !_own!.AdmitsWhole(entry)
                ? Task.FromResult<FsResult<FsRemoveResult>>(new FsResult<FsRemoveResult>.Err(AnothersWorkspace))
                : _own!.Holding(on[0]) is { } mine
                    ? new RemoveTool(_client, _root, mine.Trash).Run(on[0], ct)
                    : base.DeleteAsync(on[0], ct),
            (own, r) => r with { OriginalPath = own.Spelled(r.OriginalPath) });

    public override Task<FsResult<FsCopyResult>> CopyAsync(string sourcePath, string destinationPath,
        bool overwrite, bool createDirectories, CancellationToken ct) =>
        Within([sourcePath, destinationPath],
            on => Task.FromResult(Transfer(on, PathJail.LandingOf, (from, to) => DiskTransfer.Copy(from, to, overwrite, createDirectories))),
            (own, r) => r with { Source = own.Spelled(r.Source), Destination = own.Spelled(r.Destination) });

    // Both ends judged as the places they are and handed on as those, not as the ways to them: a command can point a
    // link elsewhere at any moment, and a tool follows it again as it opens the path. What is copied is what a link leads
    // to, what is moved the link itself; a directory a link leads to is merged into, and any other link replaced.
    private FsResult<T> Transfer<T>(string[] on, Func<string, string?> source, Func<DiskEnd, DiskEnd, FsResult<T>> transfer) where T : class
    {
        if (!_jail.TryResolve(on[0], out var from) || !_jail.TryResolve(on[1], out var to)
            || source(from) is not { } taken
            || (Directory.Exists(to) ? PathJail.LandingOf(to) : PathJail.EntryAt(to)) is not { } place)
        {
            return FsError.Invalid<T>(PathJail.DeniedMessage);
        }

        return _own!.AdmitsWhole(taken) && _own.AdmitsWhole(place)
            ? Wrote(transfer(new DiskEnd(taken, on[0]), new DiskEnd(place, on[1])), place)
            : new FsResult<T>.Err(AnothersWorkspace);
    }

    public override Task<FsResult<FsBlobReadResult>> ReadBlobAsync(string path, long offset, int length, CancellationToken ct) =>
        Within([path], on => base.ReadBlobAsync(on[0], offset, length, ct), (_, r) => r);

    public override Task<FsResult<FsBlobWriteResult>> WriteBlobAsync(BlobPart part, CancellationToken ct) =>
        Within([part.Path], async on =>
            {
                var written = await base.WriteBlobAsync(part with { Path = on[0] }, ct);
                return part.Lands ? Wrote(written, on[0]) : written;
            },
            (own, r) => r with { Path = own.Spelled(r.Path) });

    private FsResult<T> Wrote<T>(FsResult<T> result, string path) where T : class
    {
        if (result is FsResult<T>.Ok)
        {
            runner.Wrote(_jail.Combine(path));
        }

        return result;
    }

    // A command is given no path of the server's: the launcher mounts the conversation's workspace at
    // the name everybody uses, so the working directory goes down as the caller spelled it. It is
    // judged like any other path first. The launcher enters it as the command's user, who cannot
    // enter another's workspace, so this is the refusal said by name rather than the one that holds.
    public override Task<FsResult<FsExecResult>> ExecAsync(
        string path, string command, int? timeoutSeconds, CancellationToken ct) =>
        _own is { } own && !own.Admits(own.BaseOnDisk(path))
            ? Task.FromResult<FsResult<FsExecResult>>(new FsResult<FsExecResult>.Err(AnothersWorkspace))
            : runner.RunAsync(path, command, timeoutSeconds, _session, _bridge, ct);
}