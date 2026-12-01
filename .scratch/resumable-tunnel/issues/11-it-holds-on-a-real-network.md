# 11: It holds on a real network

**What to build:** Proof on a real stack, through the real proxy, with a server or outpost on another machine where possible. **Run it only when the user asks**, because it needs a running stack and a second machine. It must never point at the deployment's host.

**Blocked by:** 02: A server's mounts arrive with the connection; 06: Only the same server, still allowed, may resume; 07: A turn waits for a paused server, and a new turn does not; 08: A stopped or killed call changes nothing later; 09: A channel and its approvals survive a pause; 10: A transfer survives a pause

**Status:** ready-for-human

- [x] The full `dotnet test` and the sandbox crate's `cargo test` pass first. Any change in how long the suite takes is recorded.
- [ ] A long outpost command, a sandbox command writing to a mount, a voice approval and a large copy each survive: **reloading Caddy**, which also shows how it closes a tunnel; cutting the network for a few seconds; a silent drop; and a change of network, such as Wi-Fi to a phone's hotspot. Each runs once.
- [x] An outage longer than 60 s, an agent restart, a server restart, Stop during a drop and a revocation during a drop each end as the spec says. The time from Stop to the command's end is measured. So is how long a voice turn stays silent while it waits for a paused server.
- [ ] A laptop that sleeps for longer than the wait reconnects as a new opening, and the old command has ended.
- [x] An old outpost with the new agent, and a new outpost with the old agent, both work without resume. Both use published binaries.
- [x] With some network delay added, the time to build a session is compared with master's. The requests each server receives and how long pauses last are recorded.
- [x] Results go under Comments, with anything that behaved differently from the spec. If 60 s or the 5 s retry proves wrong, the numbers go to the user before anything changes.

## Comments

**2026-12-01, on one machine, at `b58632471`.** Everything this can check passed. **Two boxes stay open because they
need real hardware**: a real change of network (Wi-Fi to a hotspot) and a laptop that really sleeps. Both were only
imitated. One thing about retries is for the user to decide (below). Nothing in the code was changed.

### What it ran on

A stack of its own, removed afterwards: the branch's images (tagged by commit), its Caddyfile on stock Caddy 2.11.7,
the kit's vault, sandbox and voice, and the published outpost binary. The smoke stack was not used: 11 of the images it
runs no longer exist, so it could not have been put back. The model, speech and the satellite were stand-ins, so no
call was paid for. Kit servers reached Caddy only through a small TCP proxy, which made the cuts and the delay. Their
networks had no route out, and neither the deployment nor the smoke stack could be reached from them.

A row passed only if the agent's log showed the drop and the resume **between the model asking for the call and being
given its result**, on the same generation, **and** what the call left behind showed it ran once. Two early "passes" had
been cut after the call was over, and were thrown away and run again: a **new** file in the sandbox is only sent when its
command ends, so the write row rewrites notes that were already there, one a second. Times out of logs are good to about
a second: this VM's clock steps back about half a second every 30 s.

### Tests first

`dotnet test`, twice on these images: 12,692 passed, 0 failed, 242 skipped, both times. 2:42 with no image to build, and
3:05 when the run rebuilt one. Before the last fix, with 8 fewer tests, it took 2:39. **Master's suite was not timed
beside it.** `cargo test` passes. The 12 busy-machine runs on 32 cores and 60 random-cut seeds passed before this.

### Each survives, and runs once

| | Caddy reload | Cut for a few seconds | Silent drop | Another address |
|---|---|---|---|---|
| Outpost command (25 s) | yes | yes (6 s) | yes | yes |
| Sandbox writes (25 notes) | yes | yes (6 s) | yes | not run |
| Copy (48 MB, outpost to sandbox) | yes | yes (6 s) | yes | not run |
| Spoken approval | yes | yes (9 s) | yes | not run |

- **"Another address"** takes the outpost's network interface away and gives it another, 3 s later, at a new address.
  It is the nearest thing here to changing networks, and it is not that.
- **How Caddy closes a tunnel.** A reload that applies its config (`--force` here) ends the tunnels' connections at
  once, and each was carried on after 1.0 to 1.2 s. **`caddy reload` with nothing changed does not touch them.**
- **A silent drop stalls a call for 41 to 47 s in all.** The relay noticed after 19 to 25 s, **not 20 at most** as the
  rules said (`channels.md` is corrected). The cause was not looked into. A channel's check gives up after 30 s, so
  the margin is about 5 s and not 10; no check gave up first. The server pings less often, so it notices later, and
  only then is the tunnel carried on.
- **Pauses** lasted 1 s (reload), 7 s (6 s cut), 12 s (9 and 10 s cuts) and 19 to 24 s (silent drop or a new address,
  from when the relay noticed).
- The approval was spoken once, heard once and acted on once each time, with the answer given **while the voice tunnel
  was down** in the cut and the silent drop. This used the branch's own speech timeout, not the smoke kit's 3 minutes.

### Each ends as the spec says

| | What happened |
|---|---|
| Outage longer than 60 s | The call failed as the server going offline, its outcome unknown. The command ended when the wait did (the server timed the whole call at 62.1 s, 2 s of it before the cut). A new opening followed. |
| Agent restart | Every tunnel closed `Restarting`. The command ended at once, and new openings came 1 s later. |
| Server restart | Closed `Stopping`. The call failed after 0.5 s, the command ended at once, and a new opening came within 1 s. |
| Credential revoked during a drop | The call failed 0.9 s after the revocation (the command's own run time included). The command ended 1.0 s after the network came back. |
| Stop while connected | The command ended 0.05 s later. |
| Stop during a drop | The command ended 12.9 s after Stop, which was 4.8 s after the network came back (the next 5 s retry). |
| Machine frozen for 95 s | The call failed after 81 s. The command ended 0.8 s after it woke, and it came back as a new opening. **`docker pause` is not a sleeping laptop**: its clock keeps going. |

**How long a voice turn is silent** while it waits for a 4 s sandbox command, from the end of the person's words: 6.0 s
with a 1 s drop, 13.4 s with the server away for 10 s, and **61.4 s** with it away for good. It says nothing meanwhile:
the stand-in model writes nothing before its call, and a real one may.

### Old and new together

Published binaries, checked by hash: master's outpost (`6365cb14f`) with this agent, and this outpost and servers with
master's agent. Both work while connected. A drop ends the call at once, with no resume, and a new opening follows 1 s
later. Master's agent told the model that the command "was not done" when it had begun, which is what ticket 03 fixed.

### Building a session

From pressing Send to the model being asked, 12 new conversations each (median), on vault, sandbox and outpost, with
every byte held for the delay **each way**. Both ends were master's, or both this branch's.

| Delay each way | Master | This branch |
|---|---|---|
| 0 ms | 0.34 s | 0.20 s |
| 40 ms | 0.75 s | 0.36 s |
| 80 ms | 1.15 s | 0.52 s |

Each server is usually sent **2 requests a session, not 5**. Now and then vault and sandbox are sent 7, not 10, and the
outpost 3, not 6; a session at 40 and at 80 ms had those counts in the middle of its run. Why was not looked into.

### For the user: the first retry after a wait runs out

In the long outage the network came back 0.8 s after a retry, but the outpost was offline for **58 s** more. While its
tunnel is paused, a server retries every 5 s at most, but its ordinary backoff goes on doubling unseen
(`TunnelClient.ExecuteAsync`). By the end of the wait it is 60 s, so its tries go from every 5 s to one a minute. This is
"then today's backoff applies" as the spec puts it. On the retry schedule alone, with attempts that fail at once, master
would next have tried about 63 s after the drop and this branch tries at about 120 s; after that they come out about
the same. **Suggested:** hold the backoff at 5 s while paused, so that it grows 5, 10, 20 and so on once the wait has
run out. It was not changed, since the ticket sends retry numbers to the user first. Nothing here showed that the 5 s
retry itself is wrong, but this was not a real network. What was seen of the 60 s wait is next.

### For the user: the server takes longer than 40 s to notice, too

After a silent drop the tunnel was carried on 41 to 47 s after the cut (the 47 s was in a first run of two rows, both
run again under the stricter rule). That includes the server's first retry, 1 s after it notices, so it noticed up to
about 46 s after the cut. `tunnel.md` says about 40 s. `TunnelPolicyFileTests` takes 20 s + 20 s + three 5 s retries,
55 s, as fitting the 60 s wait. With 46 s that sum is 61 s. **In practice it still fits**: the first retries come 1, 2
and 4 s apart, so about three of them do. **The tightest case was not run**: the relay knows of the drop at once and the
server hears nothing. The silent cuts here silenced both ends, so the relay's wait started about 20 s late too, which
left plenty of room. Both ends overshoot by up to 5 or 6 s. That may be the tick of .NET's WebSocket keep-alive timer,
but that is a guess. Nothing was changed: the 60 s and the ping times are the user's.

### Not checked

- A real change of network, a laptop that really sleeps, and a second machine. The user offered ai370, but it is the
  deployment's own host, and nothing this could check needed it.
- A new address for the sandbox, the copy or voice. A real satellite, microphone, speech model or chat model.
- Whether 60 s and 5 s suit real networks.
- **A Caddy restart.** Only reloads were run, on stock Caddy rather than the deployment's own build. A deploy may
  restart it.
- A spoken answer given during a pause longer than about 41 s. It also has to fit voice's own speech timeout.
- **Suggested before anything leaves the deployment's machine:** an outpost on a real laptop, through a change from
  Wi-Fi to a hotspot, and one sleep longer than a minute.
