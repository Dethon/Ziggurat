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

**Refused, in a session pool exactly as in a plain container app** (2026-12-05, West Europe, probe image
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
- **Not tried:** a Foundry hosted agent, the product the user saw FUSE work in.
- The resource group `ziggurat-fuse-spike` was deleted.

**What follows.** Container Apps, plain or session pool, cannot host the sandbox with FUSE. Left open,
and the user's to choose: try Foundry hosted agents with the same probe; or nodes we control (AKS or
VMs, where the image runs as compose runs it, and a spawner is ours to build); or reopen "FUSE stays"
for the cloud only.
