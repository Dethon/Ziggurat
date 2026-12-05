# 02 — A session per conversation in the launcher

Status: needs-triage
Blocked by: 01

The launcher already forks one unit per exec. Make the unit a member of its conversation's session.

## Wanted

- **Processes:** a command sees and signals only its own conversation's.
- **`/tmp`:** private to the conversation.
- **Resources:** a memory, pids and CPU bound per conversation, and one on the container, so a
  runaway command costs its conversation and not the host.
- **Files:** a private workspace per conversation; one household folder all of them read and write.

## Not yet known — settle before splitting into tickets

- **The conversation id has to reach the launcher**, which today is told nothing about who is
  calling. It is a required field of the exec request, never ambient.
- **A pid namespace lives as long as its first process**, and a unit lives for one exec. Either each
  exec gets its own pid namespace (commands of one conversation then do not see each other either,
  and a background process cannot outlive its exec), or the launcher keeps a holder per conversation.
- **cgroups inside the container**: needs a writable, delegated cgroup v2 subtree. Under compose's
  settings on the dev box `/sys/fs/cgroup` is read-only (`mkdir`: EROFS, `../fuse-probe.py`,
  2026-12-05), so as deployed there is nothing to write a bound into. `unshare(CLONE_NEWPID)` works.
- **Every new mount and syscall** needs its line in `DockerCompose/apparmor/ziggurat-sandbox` and
  `DockerCompose/seccomp/ziggurat-sandbox.json`; the profile is installed on the host by hand.
- **The existing home** (27 GB of one shared workspace on the deployment) has to become something:
  the shared folder is the obvious reading, and it is the user's to confirm.
- The prompt, the skill, attachment landing and the ROCm override all name one persistent workspace.
