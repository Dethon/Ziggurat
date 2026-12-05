# 02 — A session per conversation in the kit's sandbox (map)

Status: needs-info

One container per household, as now; each conversation gets its own processes, `/tmp`, resource
bound and private workspace, beside the household's shared folder. Split into 04 to 09. What the code
says today (read 2026-12-05) and decides for every ticket:

- **The conversation already reaches the sandbox and is dropped there.** Every `fs_*` call carries the
  turn's `ConversationContext` in `_meta` (`McpFileSystemBackend`, `CallTurn`); `SandboxFileSystem.For`
  keeps only the bridge grant. It is the agent's word behind the `/mcp` gate, not a signed claim —
  which is enough: the isolation is against a conversation's commands, not against the agent.
- **The file tools never pass the launcher.** Read, write, glob, search, move, remove and trash run in
  the server process as uid 1700, jailed at `/`. Isolation made only of namespaces would leave every
  one of them reaching every conversation's files. The per-call view (`For`) is where they are held.
- **The prompt, the skill and the mount's resource are built once per server.** A path with a
  conversation in it cannot appear in them: the private workspace needs one spelling for everybody.
- **Attachment landing sends no conversation** (`AttachmentLanding.TryWriteAsync` resolves unbound),
  though its path already has one (`uploads/<conversation>/<message>/`).
- **A schedule or watch fires in a conversation minted for that fire**, never the one that wrote it;
  a subagent runs in its parent's. App projects are kept in `~/apps/<slug>` for later conversations.
- **The syscall filter allows `unshare` for exactly `CLONE_NEWNS`** and no `setns`; AppArmor allows no
  bind mount and no tmpfs but `/run/vfs/`; compose gives no writable cgroup (`mkdir`: EROFS) and no
  memory, pids or CPU limit. Each is a line in a file installed on the host by hand.
- **Nothing tells any server a conversation is gone.** A purge is a Redis TTL with no event; a
  deletion is WebChat's and reaches no MCP server. The sandbox's only back-calls are the bridge and
  its heartbeat. `UploadSweeper` goes by age alone; WebChat's `AttachmentSweeper` also asks whether
  the conversation still exists, having been bitten by age alone.
- One `.trash`, one adopt queue (`LauncherRunner._written`) and one hard-coded home
  (`sandbox-launcher.rs`) serve every conversation.

## Waiting on the user

1. What a schedule's or watch's fire sees, given it is a conversation of its own.
2. Where `HOME` points, and so where `pip install --user` and the model caches go.
3. How the sandbox learns a conversation is gone (the sweep in 08).
