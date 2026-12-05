# 03 — Spike: can an Azure session container run the sandbox launcher?

Type: research
Status: resolved

Handoff for a fresh session. Read `../spec.md` first; everything else needed is here.

## The question

The sandbox image's entrypoint is a root launcher that gives each command a private mount namespace
and a FUSE filesystem at `/vfs`. The user has decided FUSE stays (2026-12-05). Which Azure hosting, if
any, lets that launcher run unchanged — and if none does, what exactly is refused?

## What is known

- **Plain Azure Container Apps refuses privileged containers** (documented:
  <https://learn.microsoft.com/en-us/azure/container-apps/containers>). Expect it to fail; run it
  anyway as the control, so a refusal is on record with its errno.
- **Container Apps custom-container session pools** run each session in its own Hyper-V sandbox,
  routed by a session identifier, with a count of ready instances
  (<https://learn.microsoft.com/en-us/azure/container-apps/sessions-custom-container>,
  <https://learn.microsoft.com/en-us/azure/container-apps/session-pool>). Their docs say **nothing**
  about `/dev/fuse` or capabilities, either way.
- **Foundry hosted agents** run a per-session VM-isolated sandbox, amd64 images only, idle timeout 2
  to 240 minutes (<https://learn.microsoft.com/en-us/azure/foundry/agents/concepts/hosted-agents>).
  Docs equally silent. **The user has used something like it at work and saw FUSE working there**:
  that is the strongest evidence so far, and it is hearsay about a neighbouring product.

## What the launcher needs

Each line of `../fuse-probe.py` is one of these, taken from `sandbox-runtime/src/` (`unit.rs`,
`served.rs`, `privilege.rs`): `CAP_SYS_ADMIN`; `/dev/fuse` openable; `unshare(CLONE_NEWNS)`; `/` made
private; a tmpfs mount; a `fuse` mount; dropping from root to another uid; child subreaper. Two more
lines are for issue 02 and do not decide this spike: `unshare(CLONE_NEWPID)` and a writable cgroup v2.

The probe is verified on the dev box (2026-12-05): under compose's settings (`--cap-add SYS_ADMIN
--device /dev/fuse`) every launcher line is `ok`; in a plain container the four mount lines and
`/dev/fuse` fail with `EPERM`/`ENOENT`. So a line that fails in Azure is Azure's refusal.

## Method

1. **Access.** The Azure subscription is the user's. Ask them to run `! az login` and to name the
   subscription and a region. **Creating resources costs money: state what will be created and get a
   yes first.** One resource group, named for the spike, so one delete removes everything.
2. **Probe image.** `../fuse-probe.Dockerfile` builds an image that answers every GET on 8080 with a
   fresh report. Push it to a registry the pool can pull from (an ACR in the spike's resource group).
3. **Run it three ways**, saving each report verbatim:
   - a plain container app (the control);
   - a custom-container session pool, one request with a session identifier;
   - a Foundry hosted agent, only if the pool refuses and the user wants it tried.
   Look for any setting on the pool or session that names capabilities, devices or a security
   context, and try the probe with it. Read the current docs for the exact `az` syntax before running
   anything: none was verified when this was written.
4. **If the pool's report is all `ok`**, run the real image there: `McpServerSandbox/Dockerfile`
   (needs `base-sdk` built first), started as compose starts it, less what the pool cannot express.
   It is up when `/mcp` answers 401. One `fs_exec` of `id; cat /proc/self/status | grep Cap` over MCP
   proves the unit; `/vfs` itself needs the agent's bridge reachable and is not this spike's.
5. **Delete the resource group**, and say so in the answer.

## Also record, since the next decision needs them

- Time from first request to answer for a cold session and for a ready one, with the ~5.5 GB image
  if step 4 ran.
- Whether a session can have storage that outlives it (the private workspace and the shared folder
  both must), and how it is attached.
- Whether the AppArmor profile and seccomp file (`DockerCompose/apparmor`, `DockerCompose/seccomp`)
  have any counterpart, or the Hyper-V boundary is all there is.
- The identifier's limits: length, characters, lifetime. It will be a conversation id.

## Answer

**Container Apps refuses; a Foundry hosted agent allows it (below).** Refused in a session pool
exactly as in a plain container app (2026-12-05, West Europe, probe image
`fuse-probe:1`, 0.25 CPU / 0.5 Gi). A session container gets Docker's default capability set and no
`/dev/fuse`; the Hyper-V boundary buys the container nothing it can use.

Plain container app (the control):

```
identity: uid=0 CapEff=00000000a80425fb sys_admin=NO
kernel: 6.6.159.1-2.azl3 #1 SMP PREEMPT_DYNAMIC Tue Oct 27 03:43:52 UTC 2026
/dev/fuse opens: FAILED No such file or directory (2)
unshare(CLONE_NEWNS): FAILED Operation not permitted (1)
mount / private: FAILED Operation not permitted (1)
mount tmpfs: FAILED Operation not permitted (1)
mount fuse: FAILED No such file or directory (2)
drop to another uid: ok
subreaper: ok
unshare(CLONE_NEWPID): FAILED Operation not permitted (1)
cgroup v2 writable: no cgroup v2 here
```

Custom-container session pool, one session by identifier:

```
identity: uid=0 CapEff=00000000a80425fb sys_admin=NO
kernel: 6.6.159.1-2.azl3 #1 SMP PREEMPT_DYNAMIC Tue Oct 27 03:43:52 UTC 2026
/dev/fuse opens: FAILED No such file or directory (2)
unshare(CLONE_NEWNS): FAILED Operation not permitted (1)
mount / private: FAILED Operation not permitted (1)
mount tmpfs: FAILED Operation not permitted (1)
mount fuse: FAILED No such file or directory (2)
drop to another uid: ok
subreaper: ok
unshare(CLONE_NEWPID): FAILED Operation not permitted (1)
cgroup v2 writable: no cgroup v2 here
```

The lines the launcher cannot do without: `CAP_SYS_ADMIN`, `/dev/fuse`, `unshare(CLONE_NEWNS)`, every
mount. Dropping to another uid and the subreaper work. Step 4 (the real image) was not run: its
entrypoint would fail at the first exec.

What else was recorded:

- **Nothing to turn on.** The pool resource has no field for capabilities, devices or a security
  context (every property listed; the CLI has no such flag either), and none for a volume: a
  session has no storage that outlives it.
- **A ready session answers in 0.3 to 0.9 s.** Past the ready count there is **no cold start, only a
  429** after ~6.5 s until the pool replenishes (1 ready, identifiers three and four refused). So the
  ready count is a hard ceiling on conversations opening at once, not a latency knob.
- **Identifier:** 4 to 128 characters, alphanumerics and `| - & ^ % $ # ( ) { } [ ] ; < >` (docs);
  `.` and `_` are refused with 400 (tried).
- **No cgroup v2** inside either, and `unshare(CLONE_NEWPID)` is refused: issue 02's isolation could
  not run there either.
- Egress is off by default. The Container Apps environment took over ten minutes to create.
- The resource group `ziggurat-fuse-spike` was deleted.

### Foundry hosted agent (2026-12-05, same day)

**FUSE mounts there**, once the container creates the device node itself. A hosted agent's container
is root with every capability in a VM of its own; the platform leaves `/dev/fuse` out, the kernel has
FUSE, and `mknod /dev/fuse c 10 229` is allowed. West Europe, 0.25 CPU / 0.5 Gi, the `invocations`
protocol, a cold session:

```
identity: uid=0 CapEff=000001ffffffffff sys_admin=yes
kernel: 6.12.115-adc.6 #1 SMP Thu Nov 19 15:41:36 UTC 2026
/dev/fuse opens: FAILED No such file or directory (2)
unshare(CLONE_NEWNS): ok
mount / private: ok
mount tmpfs: ok
mount fuse: FAILED No such file or directory (2)
drop to another uid: ok
subreaper: ok
unshare(CLONE_NEWPID): ok
cgroup v2 writable: ok, controllers: cpuset cpu io memory hugetlb pids
kernel knows fuse: ok
mknod /dev/fuse: ok, created
mount fuse, after mknod: ok
```

- **Everything issue 02 wants works there too:** `unshare(CLONE_NEWPID)` and a writable cgroup v2
  with the cpu, memory and pids controllers. Compose's sandbox has neither cgroup.
- **A new session answers in ~2.0 to 2.6 s cold, 0.4 s warm**, with no ready count to hold or run
  out of (three sessions opened one after another; nothing was tried at once). The platform says
  which it was in `x-ms-debug-latency-session-start-type`.
- **The session is the conversation:** `?agent_session_id=<id>` routes to it, and the response names
  it in `x-agent-session-id`. The device node made in one call was there in the next.
- **The contract** a container has to meet, as far as this used it: listen on the port the platform
  puts in `PORT` (8088; `PORT`, `FOUNDRY_*` and `AGENT_*` are reserved and refused in a definition),
  answer `GET /readiness`, take `POST /invocations` with any body. Created with one
  `POST {project}/agents?api-version=v1`; the project's identity needs `AcrPull` on the registry.
- **Docs say, untested here:** `$HOME` persists for a session across idle periods (up to 30 days
  unused), idle timeout 120 to 14400 s, amd64 only, the image's size bounded by the CPU tier — 5 GiB
  as a disk at 1 vCPU, 20 GiB at 2, and the sandbox image is about 5.5 GB.
- **Not proved:** a served FUSE filesystem (the probe mounts one nobody answers), the real image, the
  launcher's seccomp filter, and how the agent's bridge is reached from inside a session. Whether
  `mknod` staying allowed is a promise or an accident is nowhere in the docs.
- The resource group `ziggurat-foundry-spike` was deleted; the Foundry account it held stays
  soft-deleted under that name until purged.

**What follows.** Container Apps cannot host the sandbox with FUSE; a Foundry hosted agent can, with
one `mknod` in the launcher's start. That makes it the candidate for the cloud backend: a session per
conversation, `$HOME` as the private workspace. Still open there: the household's shared folder
(nothing shared between sessions was seen), the transport (the agent calls the session; today the
sandbox dials a tunnel), and running the real image, which is the next step before any design.
