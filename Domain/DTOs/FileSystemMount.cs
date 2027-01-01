namespace Domain.DTOs;

public record FileSystemMount(string Name, string MountPoint, string Description)
{
    // Domain-tool leaf names (file_read, glob, exec, …) the backing MCP server actually exposes,
    // derived at discovery from its advertised fs_* tool set. Empty when unknown.
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    // Whether a call of the tool reaches this mount's operation: a mount that published no operations (an older
    // server) is taken to offer it, as the tool's own call would find out only by making it.
    public bool Offers(string toolName) => Capabilities.Count == 0 || Capabilities.Contains(toolName);

    // The writable, persistent directory under this mount, as the backend spells it, or null where
    // the mount declares none — which is most of them. An attachment lands here, and a mount that
    // declares nothing lands nothing rather than falling back to the mount root (ADR 0025).
    public string? Workspace { get; init; }

    // Whether attachments may be put into this mount. A separate claim from being able to run
    // commands: an outpost is a filesystem on somebody's real machine and may well execute, and a
    // person's files still belong in the sandbox (ADR 0025, refined).
    public bool IsLandingTarget { get; init; }

    // How far a command run through this mount's exec reaches, or null where it has no shell. The
    // exec screen asks this rather than the mount's name or its capabilities: a sandbox command
    // runs in the deployment's own container, an outpost's on a person's own computer, and /ha's
    // exec is a service call with no shell behind it.
    public ShellReach? ShellReach { get; init; }

    // For a mount with a shell: the names at its root the session's other mounts cannot be linked
    // at, so a command reaches those only at /vfs/<name>. Null where the mount has no shell.
    public IReadOnlyList<string>? OccupiedNames { get; init; }

    // Where the mount shares its mount point with other filesystems (FileSystemUnion), or null
    // where it is the only thing there — which is every mount but a union's members.
    public FileSystemUnion? Union { get; init; }

    // Which calls on the mount its person is asked about every time, or null where none is, as every mount from before
    // the claim: a call there is decided as any other.
    public AskedEachTimePaths? AskedEachTime { get; init; }

    // The mount's table whose rows a move there picks by a condition (`where`), or null where none does, as every mount from
    // before the claim: a move there takes what matches its patterns, and a condition is refused.
    public string? MoveTable { get; init; }

    // Whether what is there is one person's alone, down to the names of its files (PersonalCalls); false for a mount
    // from before the claim.
    public bool IsPersonal { get; init; }

    // How the mount's edit lays edits over a file (TextEditMatching): the disk's unless the mount published
    // otherwise, which a server from before the claim never did.
    public TextEditMatching EditMatching { get; init; } = TextEditMatching.Unique;

    // Whether a streamed byte write (fs_blob_write, transfer machinery no capability names) reaches this mount: a
    // cross-mount copy or move onto one that takes none is refused. A mount that published no operations (an older
    // server) is taken to, as its proxy tries the write.
    public bool TakesBytes { get; init; } = true;

    // Whether an empty directory can be made there (fs_make_directory): a mount from before the operation makes none.
    public bool MakesDirectories { get; init; } = true;

    // Whether a sandbox command may reach the mount. Not the conversation itself: what a command runs is anybody's code.
    // The prompt lists it all the same, and says so, since it calls its list complete and any other path out of reach.
    public bool ReachedByCommands { get; init; } = true;
}