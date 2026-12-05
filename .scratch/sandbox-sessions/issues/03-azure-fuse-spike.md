# 03 — Spike: can an Azure session container run the sandbox launcher?

Type: research
Status: ready-for-agent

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

Append it here under this heading — the reports verbatim, then the reading — set `Status: resolved`,
and add one line to the spec's Decisions. No ADR.

- **All launcher lines `ok` in a session pool:** the cloud backend maps a conversation to a session
  identifier and the platform is the pool. Write that up as the next issue.
- **Refused:** name the lines. The alternatives are VMs or Kubernetes nodes we control (and a spawner
  of our own, which the spec rules out for the kit but not for the cloud), or the image running
  without `/vfs` there (`McpSettings.ServesMounts` already describes that sandbox) — the second
  contradicts the user's decision, so it is theirs to reopen, not ours to pick.
