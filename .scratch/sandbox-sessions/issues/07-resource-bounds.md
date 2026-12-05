# 07 — A bound on what a conversation, and the sandbox, can use

Status: needs-triage

First, and alone worth shipping: memory, pids and CPU limits on `mcp-sandbox` in the kit's compose,
held by a conformance test, so a runaway command costs the sandbox and not the host. Then a bound per
conversation, which needs a writable cgroup v2 subtree the container does not have as deployed.

## Done: the container's bounds

`mem_limit`/`memswap_limit` (`SANDBOX_MEMORY`, default 8g, no swap), `pids_limit` (`SANDBOX_PIDS`,
2048) and `cpus` (`SANDBOX_CPUS`, no bound unless set: Docker refuses a count above the host's) on the kit's `mcp-sandbox`, each set in the kit's `.env`. The
deployment's host has 24 threads and 26 GiB, with the sandbox idle at ~100 MiB and 19 pids
(2026-12-05), so its `.env` can raise them. Not deployed.

Left: the bound per conversation.

## Measured for the bound per conversation (2026-12-05)

In the sandbox image with `SYS_ADMIN` under the repo's seccomp file, on the dev box (cgroup v2,
private cgroup namespace):

- `/sys/fs/cgroup` is mounted read-only, and `mount -o remount,rw /sys/fs/cgroup` succeeds. No
  compose change is needed for a writable subtree; AppArmor needs the remount line.
- `mkdir /sys/fs/cgroup/leaf` works after it. Controllers offered: `cpuset cpu io memory hugetlb
  pids rdma`.
- `echo "+pids +memory" > cgroup.subtree_control` is refused while processes sit in the root
  cgroup ("no internal processes"): the launcher has to move itself, tini and the server into a
  leaf of their own first.

So: at boot, remount, move what runs into a leaf, enable `pids` and `memory` for children; per
session one cgroup, entered by the unit before it starts anything, with `pids.max` and `memory.max`
set. Its `cgroup.kill` is then also how a session ends, in place of killing the holder. Not tried
on the deployment's host.
