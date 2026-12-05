---
paths:
  - "McpServerSandbox/**"
  - "Infrastructure/Clients/Bash/**"
  - "Domain/Tools/Files/SandboxFileSystem.cs"
  - "sandbox-runtime/**"
  - "Domain/Tools/FileSystem/Bridge/**"
  - "Domain/Tools/FileSystem/VfsExecTool.cs"
  - "Agent/App/VfsBridgeApi.cs"
---

# The Sandbox

Launcher, daemon and action helper: `sandbox-runtime/CLAUDE.md`; commit and cache rules: `sandbox-runtime/src/vfs/core.rs`'s header.

- **A command's environment is an allowlist** (`CommandEnvironment.Minimal`), so a secret added to the server's later stays out. Only the outpost inherits.
- **Pinned tools**: DuckDB at the Sugary server's version; Node an LTS that still bundles corepack (Node 25 dropped it). A bump changes the version and both per-arch SHA-256s (`SandboxAppBuildE2ETests`).
- **A network of its own**: no other kit service joins `sandbox`, or a command could forge the identity headers the proxy's servers believe (`TenantKitConformanceTests`). It reaches the agent only through the tunnel's `vfs-bridge` back-call.
- **Commands run through the root launcher as PUID**, never as the server's uid. Compose: no `user:`, `SYS_ADMIN`, AppArmor `DockerCompose/apparmor/ziggurat-sandbox` (**installed on the host by hand**; `docker-default` denies every mount and prod enforces it) and `DockerCompose/seccomp/ziggurat-sandbox.json`. Every stack starts the image through `SandboxContainer.AsCompose()`. Files the server's tools create are adopted by named path, never a walk of the home.
- **The bridge has one gate** (`VfsCall.Unasked`): an operation runs only where the equivalent file tool call would run unasked, else `EACCES`, never a wait. `/api/vfs-bridge` is never routed by the public proxy (`VfsBridgeApiTests`). Outposts and the sandbox are never served (`VfsCall.IsServed`). The caller is carried from mint, else a shell write to `/watchers` reaches Home Assistant as nobody. Conversations share the home and can see each other's processes.
- **The container is bounded** in memory (no swap) and pids by the kit's compose, and in CPUs where its `.env` says how many (a default above a host's count would stop the kit at `up`); `SandboxContainer` starts every test stack under the same memory and pids defaults (`TenantKitConformanceTests`). No bound per conversation yet: the container's cgroup is read-only.
- **Every call names its conversation, as a required value at each step** (`ConversationKey`: `FileSystemCaller` → `SandboxFileSystem.For` → `ICommandRunner` → the launcher's `conversation`, no serde default). A call naming none is refused by name on both routes (file tools and exec), never served from a shared place. The key is spelled in two places **kept in step by hand**: `Domain/Channels/ConversationKey.cs` and `protocol.rs`.
- **A conversation's workspace is its own; the home is everybody's.** `/workspace` is one name for all and a directory per conversation under `/workspaces` (`WorkspaceDir`/`WorkspacesDir` and `sandbox-launcher.rs`, **kept in step by hand**). Two halves hold it, and each needs the other:
  - **Commands** get it bind-mounted by the unit, or do not run. `/workspaces` is the server uid's, mode 0300: no command enters it, nothing lists it.
  - **File tools** run in the server, which can enter every workspace, so `SandboxFileSystem`'s view rewrites the name on the way in and back on the way out, and refuses any path that physically lands in another's (a link counts). **An operation the disk root gains must be taken by the view** (`SandboxWorkspaceTests` fails otherwise). An absolute link into `/workspace/…` reads as missing to the file tools: the server has no mount there.
  - **A fire works where its schedule or watch was written** (user's decision, 2026-12-05), and **only the agent's signature says where**: the workspace is a claim of the delegation (`Delegation.Workspace`), believed once the fire is admitted and never from anything its server stamped (a watch's metadata is editable in the home). A fire acting for nobody has none. It is the *last* writer's, as the person it acts for is; one a fire rewrites keeps that fire's workspace. The command still runs as the fire (`CommandSession`).
  - `/tmp` is kept the same way (`TmpDir`/`TmpsDir`, on the container's own disk, emptied at boot), keyed by the conversation itself: a fire shares its writer's workspace, never its `/tmp`. The server's own `/tmp` is no caller's: a walk from the root shows nothing in it, and a link a command made to `/tmp` leads the file tools there, not to the conversation's (nothing of a conversation's is staged in it).
- **A conversation's commands share a session and see nobody else's processes** (`session.rs`): one pid namespace per conversation, alive while anything runs in it, so a later command can stop what an earlier one started. Its `/proc` is a fresh mount without Docker's masks; what keeps a command out of it is the files' own modes and the AppArmor profile (`SandboxSessionE2ETests`). `/var/tmp`, `/dev/shm` and the network are still every conversation's.
  - Trash follows the file: a workspace's own `.trash`, or the home's. What a command downloads to reuse is cached in the home (`CommandEnvironment`).
- **The call token never goes in argv or environment** (`SandboxMountsE2ETests` hunts for it).
- **`/vfs` is one FUSE filesystem** — `ServedMount.Root` and the launcher's `MOUNTPOINT` are **kept in step by hand** — with links, never bind mounts, so a rename between mounts is one rename. A daemon that cannot mount costs the command its mounts, never the command.
- An unsized mount is served with direct I/O (a zero size reads as empty, silently).
- **Writes commit when the command means them**: an existing file on the last release of its write handles, **never on flush**; a new file only once renamed onto a path, an action runs, or the command ends (`sed -i`'s temp never reaches the mount). bash swallows refusals at close, so `vfsChanges` is the agent's only reliable record.
- Between the home and a mount the kernel makes `mv` copy + unlink, so mount-to-home cannot ask the move-out question; accepted.
- **A killed command commits nothing**: the token is revoked before the tree is killed. A revocation the bridge did not hear makes the daemon seal and **exit at once**, since a request out on a paused tunnel would be applied on resume. Operations past the gate finish even when hung up on, and the exec tool waits for them (`VfsCall.SettledAsync`) before reading the change log (`SandboxOverTunnelE2ETests`).
- **A cut-short listing must stay flagged** (`BridgeListing.Truncated`): elsewhere the daemon answers a name a cached listing lacks ENOENT, and a command told so would create over a file still there.
- **Action files are one static ELF, mode 0111, never a shebang script** (the interpreter would need read).
- **exec runs where the files are.** On a served mount with no shell of its own, exec runs in the session's sandbox at `/vfs/<name>/…` — `ExecReach.SandboxFor`, the one rule for route and screen — screened at `Contained` reach. One bare action file run alone is not screened (screening `./turn_on` asked a person to approve their own AC) and skips the sandbox where the mount has its own exec; `BareAction.Parse` decides, fuzzed against bash by `BareActionTests`. A rerouted working directory containing `..` runs nowhere.
