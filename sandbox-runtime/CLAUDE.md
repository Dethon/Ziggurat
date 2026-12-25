# sandbox-runtime

The sandbox image's root entrypoint (launcher, per-exec FUSE daemon, action helper), built inside `McpServerSandbox/Dockerfile`. Each module's header says how it works; this is what must not change.

- `cargo test` must pass with no .NET built, no Docker and no root; kernel and root behaviour is `Tests/E2E/Sandbox/SandboxLauncherE2ETests.cs`'s.
- **Binaries live in `src/bins/`, never `src/bin/`**: `.dockerignore` drops every `**/bin`.
- **Every mount the launcher, unit or daemon makes is in `DockerCompose/apparmor/ziggurat-sandbox`**; a missing line fails every exec on prod while dev and `cargo test` stay green.
- **A new syscall from Docker's SYS_ADMIN block needs its rule in `DockerCompose/seccomp/ziggurat-sandbox.json`.** Under `docker-compose.override.debug.yml` the service carries both seccomp entries, and which one wins is unchecked.
- Between fork and exec (`privilege.rs`): raw syscalls on memory prepared before the fork, no allocation or formatting.

## The launcher

- It parses one JSON line per exec and nothing else the agent sends; `protocol.rs` ↔ `LauncherRunner`. Whose command and workspace it is has no serde default.
- **A command must never read the server, nor get a command of its own**: the server (holding the MCP secret) runs as 1700, and the socket is its alone.
- **Adopt only the paths the server names**; never walk the home (172k entries on prod, ~430 ms per command).
- **Root never acts on a name**: each entry is held by an `O_PATH|O_NOFOLLOW` descriptor.
- **Never trust a session's recorded pid**: the holder's lock is the only proof it lives. `drop` leaves the lock files: one removed under a waiting exec makes two sessions for one conversation.
- **The holder stays uid 0 with no capability**: joining is `setns`, allowed only to who could trace the holder. As any other uid, every second exec fails EPERM.
- **The unit enters the cgroup before the session**, so the holder is born bounded; what the launcher starts outside a conversation belongs in `base`.
- **No workspace or `/tmp` mounted, no command**; a daemon that fails costs only the mounts.
- The record line on stderr names the conversation and how it ended, **never the command or its output**.

## The daemon

- **It answers only its own exec**: a caller not descended from the unit gets `EACCES`, uncached (pids are reused).
- It mounts as root before asking the bridge anything, then drops to 1701 while still single-threaded.
- Kernel TTLs stay zero: no kernel cache may outlive a bridge write.
