# sandbox-runtime

The sandbox image's root entrypoint (launcher, per-exec FUSE daemon, action helper), built inside `McpServerSandbox/Dockerfile`.

- **Standalone**, outside the .NET solution. `cargo test` must pass with no .NET built, no Docker and no root; kernel/root behaviour is `Tests/E2E/Sandbox/SandboxLauncherE2ETests.cs`'s.
- **Same pinned toolchain** as the other crates (`rust-toolchain.toml`); never bump one alone.
- **Binaries live in `src/bins/`, never `src/bin/`**: `.dockerignore` drops every `**/bin`.

## The launcher

- **Two uids**: the server (holding the MCP secret) runs as 1700 so a command (PUID) cannot read its environment, trace or kill it.
- **Adopt only the paths the server names**; never walk the home (172k entries on prod, ~430 ms per command, 2026-11-18).
- **Root walks never act on a name**: each entry is held by an `O_PATH|O_NOFOLLOW` descriptor, so a link swapped in mid-walk is not followed.
- **The socket is the server's alone** (0600, `SO_PEERCRED` checked): a command must never get a command of its own.
- **Two unit processes per exec**: unsharing changes the caller, and the accept loop must keep the container's namespace. `unit` reads the request, enters the conversation's session and starts `exec` inside it, which does the work. A process that entered a pid namespace is not in it (only its children are) and can start no thread, so `unit` only spawns and waits; the request goes down a pipe, never argv.
- **A session is a pid namespace with a holder as its pid 1** (`session.rs`, `sandbox-launcher session`). Its two locks are the contract: the holder's own, released by the kernel when it dies, is the only proof a session lives (**never trust the recorded pid alone**); the join lock is held by an entering unit until its `exec` is inside, and taken by the holder before it exits.
- **The holder stays uid 0 with no capability**: joining is `setns`, which the kernel allows only to somebody who could trace the holder, and the container has no `CAP_SYS_PTRACE`. As any other uid, every second exec of a conversation fails EPERM.
- **A request says what it asks** (`do`: `exec`, `list`, `drop`; `protocol.rs`). `drop` ends the session under the join lock, then removes the workspace and `/tmp`; **the lock files stay**, since one removed under a waiting exec makes two sessions for one conversation.
- **The unit enters the conversation's cgroup before its session** (`cgroup.rs`), so the holder is born bounded. A cgroup with children under control holds no process: anything the launcher starts outside a conversation belongs in `base`. The sweep may remove an empty cgroup between its making and its entering; `enter` retries.
- **`exec` mounts its own `/proc`** in its mount namespace, so the subreaper's kill, the daemon's descent check and FUSE's caller pids all read the session's pids.
- **The whole bounding set is dropped**: the container holds SYS_ADMIN and a setuid-root binary would regain it. `seccomp.rs` refuses user namespaces, which Docker allows a SYS_ADMIN container. Supplementary groups stay (`render` is the GPU).
- **Protocol (`protocol.rs` ↔ `LauncherRunner`)**: one JSON line each way; hang-up cancels; signal exit `128+n`, timeout `-1`.
- **Every request names its conversation** (`ConversationKey`, validated as one plain path segment; no serde default). The unit writes one record line per exec to stderr: the conversation and how it ended, **never the command or its output**.
- **The conversation's workspace is mounted at `/workspace`, and its `/tmp` at `/tmp`, before the command, or the command does not run** (`workspace.rs`; `/tmp` is keyed by `conversation`, the workspace by `workspace`): unlike the daemon, whose failure costs only the mounts. Held by descriptor before root owns or mounts it, since the server can write in `/workspaces`.
- The timeout covers the command **and its pipes**; the kill reaches every descendant the subreaper collected.

## The daemon

- **It answers only its own exec**: a caller not descended from the unit gets `EACCES`, uncached (pids are reused), or another session could enter via `/proc/<pid>/root`.
- **Root only to mount**: it mounts and binds the action socket before asking the bridge anything, then drops to 1701 like a command, while still single-threaded (`give_up_root` enforces it).
- Kernel TTLs stay zero: no kernel cache may outlive a bridge write.
- The unit spares the daemon from the kill-tree and waits for its `done`, so the change log is whole when exec returns.

## The action helper

- A non-UTF-8 argument is refused, never rewritten.
- The daemon answers only a descendant of the unit (its parent, asked once at start) and reads one bounded line.

## Invariants

- **Every mount the launcher, unit or daemon makes is in `DockerCompose/apparmor/ziggurat-sandbox`**; a missing line fails every exec on prod while dev and `cargo test` stay green.
- **A new syscall from Docker's SYS_ADMIN block needs its rule in `DockerCompose/seccomp/ziggurat-sandbox.json`** (today: `unshare` of a mount or a pid namespace, `setns` into a pid namespace). Under `docker-compose.override.debug.yml` the service carries both seccomp entries and which one wins is unchecked.
- Between fork and exec (`privilege.rs`): raw syscalls on memory prepared before the fork, no allocation or formatting.
- The launcher parses one JSON line per exec and nothing else the agent sends.
