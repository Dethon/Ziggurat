# Sandbox sessions

One sandbox **session per conversation**: its own processes, `/tmp`, resource bounds and private
workspace, beside a household folder every conversation shares. In a household's kit the launcher
makes the session inside the one container; in the cloud the same session key is the platform's
session identifier, and the platform is the spawner and the pool.

## Decisions (user, 2026-12-05)

- **Isolate per conversation:** processes and `/tmp`; resource exhaustion; files in the home.
- **What carries over between a household's conversations:** one shared folder, read and write.
- **FUSE stays.** A command sees the session's other mounts at `/vfs` in the cloud as in the kit.
- **The cloud is where this is going** (pieces of the stack on Azure container apps), which is why
  the unit is a session and not a hardened single container.
- **A workspace dies with its conversation** (2026-12-05): at the conversation's own purge horizon
  (`Domain/retention.json`, 365 days, as attachments already do) and at once when a person deletes
  it. The shared folder is never swept.
- **A schedule's or watch's fire sees its creator's workspace** (2026-12-05): a fire is a
  conversation of its own, and also gets the private workspace of the conversation that wrote the
  schedule. So that workspace lives while the schedule does.
- **`HOME` is the private workspace; download caches are shared** (2026-12-05): pip, npm and model
  caches point into the household's shared folder, so a model is fetched once per household.
- **The agent tells the sandbox which conversations are gone** (2026-12-05): it lists the
  workspaces through a sandbox tool and drops those whose conversation no longer exists. No new
  back-call, so nothing more for a command to dial.
- **The cloud is set aside for now** (2026-12-05). The spike's answer stands in issue 03; the kit's
  launcher is what gets built.
- **No spawner or pool of our own in the kit.** Nothing in either compose holds the Docker socket
  (checked), and a spawner would be root on the host beside the container that runs model-written
  commands. A sandbox container answers HTTP ~1.0 s after `docker run` on the dev box and idles at
  ~60 MiB on the deployment, so a pool buys nothing there.

- **Azure Container Apps cannot host the sandbox with FUSE** (spike, 2026-12-05,
  `issues/03-azure-fuse-spike.md`): a session pool container has no `SYS_ADMIN` and no `/dev/fuse`,
  with no setting to grant either, and no storage that outlives a session.
- **A Foundry hosted agent can** (same spike): root with every capability in its own VM, FUSE
  mounts after `mknod /dev/fuse`, pid namespaces and cgroups work, ~2 s cold and 0.4 s warm per
  session. The candidate for the cloud backend; the real image has not run there yet.

## What was measured (2026-12-05)

- Each exec unshares **only the mount namespace** (`sandbox-runtime/src/unit.rs`, `isolate`): a
  command sees and can signal every other conversation's processes, and shares `/tmp` and the home.
- The kit's `mcp-sandbox` sets **no memory, pids or CPU limit**; the deployment's shows the host's
  whole memory as its ceiling.
- **No conversation id reaches the launcher**: `protocol.rs` and `LauncherRunner` carry none.
- A sandbox home in use: 5.8 GB in `.local`, 21 GB in `.cache`, nine venvs.

## Issues

1. `issues/01-image-tooling.md` — the image carries what agents kept installing. Implemented.
2. `issues/02-launcher-sessions.md` — the map for the kit's sessions, and what the code says today.
3. `issues/03-azure-fuse-spike.md` — resolved; the cloud is set aside.
4. `issues/04-conversation-reaches-the-launcher.md`
5. `issues/05-private-workspace-and-shared-folder.md`
6. `issues/06-own-processes-and-tmp.md`
7. `issues/07-resource-bounds.md`
8. `issues/08-workspace-sweep.md`
9. `issues/09-the-existing-home.md`

## Open

- How the private workspace and the shared folder are spelled as virtual paths, and where an
  attachment lands (ADR 0025 has the mount declare one workspace).
- The transport in the cloud: the agent calls a pool endpoint with the session identifier, where the
  kit's sandbox dials a tunnel as the one server name `sandbox` (one tunnel per household and name).
