---
paths:
  - "McpServerSandbox/**"
  - "Infrastructure/Clients/Bash/**"
  - "Domain/Tools/Files/SandboxFileSystem.cs"
  - "sandbox-runtime/**"
  - "Domain/Tools/FileSystem/Bridge/**"
  - "Domain/Tools/FileSystem/VfsExecTool.cs"
  - "Agent/App/VfsBridgeApi.cs"
  - "DockerCompose/apparmor/ziggurat-sandbox"
  - "DockerCompose/seccomp/ziggurat-sandbox.json"
---

# The sandbox

Launcher, daemon and action helper: `sandbox-runtime/CLAUDE.md`; commit and cache rules: `sandbox-runtime/src/vfs/core.rs`'s header.

- **Kept in step by hand**: `Domain/Channels/ConversationKey.cs` and `protocol.rs`; `WorkspaceDir`/`WorkspacesDir` and `sandbox-launcher.rs`; `ServedMount.Root` and the launcher's `MOUNTPOINT`; DuckDB's version and the Sugary server's. A tool bump changes the version and both per-arch SHA-256s; Node stays an LTS that bundles corepack.
- The AppArmor profile is **installed on the host by hand**; `docker-default` denies every mount, and prod enforces it.
- **A command's environment is an allowlist** (`CommandEnvironment.Minimal`), so a secret added to the server later stays out. The call token never goes in argv or environment.
- **A network of its own**: no other kit service joins `sandbox`, or a command could forge the identity headers the proxy's servers believe.
- `app-run`/`app-build` commit their copy of an app only where the copy and the app agree (user's decision, 2026-12-20: a fix made where a test ran is never lost).

## Conversations

- **Every call names its conversation, as a required value at each step**; one naming none is refused, never served from a shared place.
- **A conversation's workspace is its own; the home is everybody's.** Commands get it bind-mounted or do not run; file tools run in the server, which can enter every workspace, so `SandboxFileSystem`'s view rewrites the name and refuses a path that physically lands in another's. **An operation the disk root gains must be taken by the view.**
- **A fire works where its schedule or watch was written** (user's decision, 2026-12-05), and **only the agent's signature says where** (`Delegation.Workspace`): a watch's metadata is editable in the home. It shares its writer's workspace, never its `/tmp`.
- **A side chat works in its main chat's workspace** (user's decision, 2026-12-29): files and commands go by `ConversationContext.Workspace`, never the conversation's own id.
- **What is kept of a conversation goes when the agent says it is gone** (`KeptConversationSweep`), never by the sandbox's own judgment. **Whatever cannot be asked keeps everything.**
- `/var/tmp`, `/dev/shm` and the network are still every conversation's.

## The bridge

- **One gate** (`VfsCall.Unasked`): an operation runs only where the equivalent file tool call would run unasked, else `EACCES`, never a wait. Outposts and the sandbox are never served. The caller is carried from mint, else a shell write to `/watchers` reaches Home Assistant as nobody.
- **Writes commit when the command means them**, never on flush; bash swallows refusals at close, so `vfsChanges` is the agent's only reliable record.
- An unsized mount is served with direct I/O (a zero size reads as empty, silently).
- **A killed command commits nothing**: the token is revoked before the tree is killed. Operations past the gate finish even when hung up on, and the exec tool waits for them before reading the change log.
- **A cut-short listing must stay flagged** (`BridgeListing.Truncated`), or a command told ENOENT creates over a file still there.
- Between the home and a mount `mv` is copy + unlink, so mount-to-home cannot ask the move-out question; accepted.
- **exec runs where the files are**: on a mount with no shell, in the sandbox at `/vfs/<name>/…` (`ExecReach.SandboxFor`, the one rule for route and screen). One bare action file run alone is not screened: screening `./turn_on` asked a person to approve their own AC.
