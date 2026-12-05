# 06 — A conversation's own processes and /tmp

Status: implemented, awaiting deploy
Blocked by: 04

A command sees and signals only its conversation's processes, and has a `/tmp` of its own.

Unsettled: a pid namespace lives as long as its first process and a unit lives for one exec, while a
conversation's execs overlap (parallel tools, subagents). Either a namespace per exec, or a holder
per conversation that later execs join (`setns`, which the filter refuses today). The FUSE daemon's
"the caller descends from the unit" check reads pids and `/proc`, which a new namespace changes.
Also closes what 05 leaves open: a command reaching a running sibling's workspace through
`/proc/<pid>/cwd`. Needs `CLONE_NEWPID` (and `setns` if joined) in the seccomp file and a tmpfs line in AppArmor.

## Done (2026-12-05)

- **A session per conversation, not per exec** (how "its conversation's processes" was read; not
  asked): one pid namespace per conversation key, started by the first exec and joined by later
  ones (`setns`), alive while anything runs in it. A later command sees and stops what an earlier one
  left running; no other conversation's command sees it, by any pid.
- **Shape:** the launcher's `unit` reads the request, enters the session and starts `exec` inside
  it. `exec` mounts its own `/proc` and does everything the unit did. The session's pid 1 is a
  holder that reaps and exits when alone; two `flock`s decide between "join" and "empty, so exit".
- **`/tmp`** is a directory per conversation under `/run/sandbox/tmp`, bind-mounted for commands
  and rewritten for the file tools like the workspace (`ConversationDirectories`), emptied at boot.
  Keyed by the conversation, so a fire does not share its writer's.
- Closes 05's gap: `/proc/<pid>/cwd` of another conversation's command is not there.
- **Seccomp:** `unshare(CLONE_NEWPID)` and `setns(…, CLONE_NEWPID)` allowed to a SYS_ADMIN process;
  the E2E container runs under the file. **AppArmor:** a `proc` mount and the `/tmp` bind, parsed
  only: with the workspace's bind, three lines to install on the host before the deploy.

## Found on the real image

- A holder dropped to another uid cannot be joined: `setns` on its pidfd is EPERM without
  `CAP_SYS_PTRACE`. It stays uid 0 with every capability dropped.
- The fresh `/proc` has none of Docker's masks. As the command user: `/proc/sys` and
  `sysrq-trigger` are not writable, `kcore` and the holder's `environ`, `cwd` and `root` not
  readable. Readable where the container's hid them (run as the command user, dev box kernel
  6.18): `/proc/keys`, `/proc/scsi`, `/proc/acpi`, `/proc/interrupts`. Not readable:
  `timer_list`, `latency_stats`, `sched_debug`, `asound`. Not re-masked: each mask is one more
  mount line the host's AppArmor profile must carry, and a refused one fails every command.
- The holder must give up its own lock before the join lock, by hand: released together at exit,
  an exec could be let in while the session still read as held, and join a dead namespace.

## Left

- `/var/tmp`, `/dev/shm`, abstract sockets and the network are still shared between conversations.
- A background job nobody stops lives until the container restarts, with its session. Ticket 08
  ends a gone conversation's session (kill the holder: the kernel kills the rest), and drops its
  `/tmp` directory and its two lock files in `/run/sandbox/sessions`.
- Per-conversation bounds (07) have the session to hang a cgroup on; nothing is bounded yet.
