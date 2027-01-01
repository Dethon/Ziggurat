---
paths:
  - "Domain/Contracts/*FileSystem*.cs"
  - "Domain/Contracts/ICallerBoundBackend.cs"
  - "Domain/Conversations/ConversationFileSystem.cs"
  - "Domain/Contracts/IReadSnapshots.cs"
  - "Domain/Contracts/ITableEngine.cs"
  - "Domain/Contracts/IVfsBridge.cs"
  - "Domain/DTOs/FileSystem/**"
  - "Domain/DTOs/FileSystem*.cs"
  - "Domain/DTOs/ShellReach.cs"
  - "Domain/Tools/FileSystem/**"
  - "Domain/Tools/Files/**"
  - "Domain/Tools/Text/**"
  - "Domain/Tools/**/*FileSystem*.cs"
  - "Infrastructure/Utils/FileSystemServer*.cs"
  - "Infrastructure/Agents/Mcp/McpFileSystem*.cs"
  - "Infrastructure/Agents/VirtualFileSystemRegistry.cs"
  - "Infrastructure/Agents/VfsBridge.cs"
  - "Infrastructure/Agents/OutpostEndpoints.cs"
  - "Infrastructure/Clients/LocalFileSystemClient.cs"
  - "Mcp.Tables/**"
---

# Virtual filesystem

What `file_read` does with pictures, videos, recordings and PDFs: `media-reading.md`.

- **A backend declares capability by overriding**, per operation, never per path. Never hand-write an `fs_*` tool or `filesystem://` resource, and never an override that only delegates to base: it still advertises.
- **Older outposts and kit servers stay served**: a call naming no `filesystem` goes to the first registered; a resource publishing no `operations` mounts the server's whole tool set. Extension fields are only added; a changed meaning is a new extension id.
- **Nothing a mount description reads may change under a running server** (the SDK rebuilds options per request).
- **`Workspace`, `IsLandingTarget` and `ShellReach` are claims the mount publishes**; never replace them with a constant, a name check or "the mount that executes": an outpost would receive somebody's attachments (`docs/adr/0025`).
- **Tools never reach across mounts.** A server's tool that takes files declares where (`FileArguments`), and the session copies them over for the length of the call (`BroughtFiles`), only where `copy` would run unasked.
- **A mount is asked before a path leaves it**: a cross-mount move is copy + delete, so `fs_move_out_check` precedes any byte (`docs/adr/0015`).
- **A transfer deletes its source by what the glob told it**: a mount that skips links names them in `Links` when asked for everything (`**/*`), or a move loses them. Within a disk both ends go through `DiskTransfer`, which refuses before anything is made.
- **A move of many is one call** (`patterns`, `where`), and what each picks is the mount's own glob or table, never the agent's reading of names. A mount that publishes `moveTable` takes it whole as one change (`fs_move_matching`); any other has its matches moved one by one (`MatchingMove`). `where` where no table is published is refused, never ignored, and a session with no such mount is not offered it.
- **An empty directory is an operation of its own** (`fs_make_directory`), reached by a `text_create` whose path ends in `/` and by a command's `mkdir`. A mount that keeps none does not override it, so that both say so.
- **A byte write goes through the mount's `ArrivingFiles`**, never to its path: the parts of one `transfer` are kept aside until the one that says `last`, and a mount supplies only where they rest and where the file goes (`IArrivalPlace`). Its names (`ArrivingFiles.IsOne`) are nobody's files: a walk of a mount's disk past `DiskWalk` leaves them out itself.
- **An older agent names no transfer and an older server ignores the name**: both write each part in place. `arrivesWhole` in a mount's description says its server does not, and only without it is a transfer cut short said to leave half a file.
- **The backend's path spelling never reaches the model**: echo the caller's string or use `FileSystemResolution.ToVirtualPath` (`docs/adr/0016`).
- **A tool resolves as its caller**, through `registry.Resolve(path, arguments)`; nothing reads the invocation in flight, and an unbound backend acts for nobody. A registry read outside any conversation (`ViewerRegistries`) is for a verified identity and **never mounts outposts**.
- **A call may write nowhere** (a built app's check, `apps.md`): a `WriteMock` applies where the call resolves, never in a tool. `EditMatching` must say what the mount's `EditAsync` does, since mocked edits judge by it.
- **Text is told by what a file holds** (`TextFile`), never by a shared list of names. An owner's list is asked first; **no list is not an empty list**.
- `DiskWalk`'s reparse-point skip is load-bearing. Glob matches come in enumeration order (traded for the early exit); don't add a sort.
- **An action file runs and is never opened** (`FsError.ExecutableOnly`). Every mount, and `MockedBackend`, runs it from its directory and at its own path alike. A catalog whose actions take words reads its line with `ActionLine`, never a split: the bridge sends `BareAction.Render`'s quoting.
- **A mount publishes what its person is asked about each time** (`AskedEachTime`): the paths whose changes, the action files whose runs. The agent asks; a sandbox command and an app's page are refused, since nobody can be asked there. An agent from before the field asks nothing, so what must never happen unasked the server refuses for itself too.
- **What such a call would do is said by its mount** (`fs_preview`, the agent's alone), never by the model, and is what the card shows. Its digest (`Agrees`) goes back with the call in `_meta` (`AgreedMetaKey`), which no argument can set: a server does what the digest is of or refuses. An error in place of a preview is the call's own answer, and nobody is asked.
- **A mount says whether what it holds is one person's alone** (`IsPersonal`): a failed call naming a path of it is measured by its code, never its words (`PersonalCalls`).
- **A mount with tables answers SQL, and its tables are not text.** The statement is trusted with nothing: fresh in-memory database, no file access or extensions, a time bound. **One read is one version** (`IReadSnapshots`): each chunk is asked at exactly the offset the last ended.
- **A union** forms only where every mount at the point declares one. One id is one entry across members, and an entry missing while a member is away is `transient_dependency`, never `not_found`.
- **`/conversation` is the agent's own mount, for a persona's session alone**: never in a sandbox command (`ReachedByCommands`), an app's ask or `ViewerRegistries`. **Whatever a session mounts, its prompt lists**: the mounts section calls its list complete and other paths out of reach, and a model held that against `/conversation` when it was left out (prod, 2026-12-30).
- Mount points are first-wins in `OutpostEndpoints.Compose` order, never dial-completion order, so a rogue binary's claim loses (`outpost.md`).
