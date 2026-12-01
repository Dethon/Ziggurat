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
imitated. No code was changed for these runs. **Afterwards the user agreed to two things**: the retry change, and the
tightest silent drop, both below. Neither was run on the stack. **Later that day** an outpost on a second machine
changed between Ethernet and Wi-Fi under its calls ("A second machine, over Ethernet and Wi-Fi"). Both boxes are
still open: what changed links there was a proxy, and no link of the machine's was taken down.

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

**After the retry change and the one-sided drop's test** (3 tests more), on images built from that code:

| Run | Result | Time |
|---|---|---|
| Most images rebuilt by the run | 12,695 passed, 0 failed, 242 skipped | 3:15 |
| Nothing rebuilt, **the disk overloaded by something else** | 12,693 passed, **2 failed**, 242 skipped | 7:06 |
| Nothing rebuilt, that stopped | 12,695 passed, 0 failed, 242 skipped | 2:27 |

The two that failed (`SameOriginSvgFetchTests.ASameOriginSvg_...` and
`PasswordValueMaskingTests.APasswordThePagesOwnScriptFilled_...`) each gave up opening a page after 30 s. This branch
changes no browser code, and another session's probe was reading the disk without pause for that whole run. That it was
the cause was not shown. The new class takes 50 s of real time and is never the last to finish. 40 more random-cut seeds
(800 to 839) passed with every core busy.

### Each survives, and runs once

| | Caddy reload | Cut for a few seconds | Silent drop | Another address |
|---|---|---|---|---|
| Outpost command (25 s) | yes | yes (6 s) | yes | yes |
| Sandbox writes (25 notes) | yes | yes (6 s) | yes | not run |
| Copy (48 MB, outpost to sandbox) | yes | yes (6 s) | yes | yes, from ai370 (below) |
| Spoken approval | yes | yes (9 s) | yes | not run |

- **"Another address"** takes the outpost's network interface away and gives it another, 3 s later, at a new address.
  It is the nearest thing here to changing networks, and it is not that.
- **How Caddy closes a tunnel.** A reload that applies its config (`--force` here) ends the tunnels' connections at
  once, and each was carried on after 1.0 to 1.2 s. **`caddy reload` with nothing changed does not touch them.**
- **A silent drop stalls a call for 41 to 47 s in all.** The relay noticed after 19 to 25 s, **not 20 at most** as the
  rules said (`channels.md` is corrected; the cause is below). A channel's check gives up after 30 s, so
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

### Decided: the retries after a wait runs out

In the long outage the network came back 0.8 s after a retry, but the outpost was offline for **58 s** more. While its
tunnel was paused, a server retried every 5 s at most, but its ordinary backoff went on doubling unseen
(`TunnelClient.ExecuteAsync`). By the end of the wait it was 60 s, so its tries went from every 5 s to one a minute. On
the retry schedule alone, with attempts that fail at once, master would next have tried about 63 s after the drop and
this branch tried at about 120 s; after that they came out about the same.

**Changed, as the user decided on 2026-12-01**: the backoff is held at 5 s while the tunnel is paused, and then goes on
from there (5, 10, 20, 40 and 60 s). A tunnel that cannot be carried on is backed off from as before, and a refusal
still waits the most. `AServerWhoseWaitRanOut_IsTriedLessOften_FromHowOftenItWas` failed first, waiting for a retry
after 3 s that never came. It also catches a backoff that never grows again.
`ATunnelThatCannotBeCarriedOn_IsBackedOffFromAtOnce` holds protocol 1's schedule. It takes effect on servers and
outposts with the new code. **It was tested with a fake clock, not on the stack.**

### Decided: the tightest silent drop fits

**Why noticing takes longer than 20 s and 40 s.** .NET 11.0.0, which is what the images run, looks at a WebSocket's pings
only every quarter of the shorter of its two settings (`ManagedWebSocket.KeepAlive.cs`, read at `v11.0.0`). When to ping
and whether the answer is late are each looked at that way, so each can be one look late: **up to 25 s** for the
relay (10 + 10 + 2 x 2.5) and **up to 50 s** for a server (20 + 20 + 2 x 5). What was measured above fits that.

**The case with the least room is when the relay knows at once and the server is told nothing.** The relay's 60 s starts
at the cut, and the server still needs up to 50 s. `TunnelOneSidedDropTests` runs it in real time with the deployment's
own settings: five servers at once, each having last heard from the relay a second later between two looks than the one
before. Each has a call in flight, whose answer it writes to the dead connection.

| | Carried on after the cut |
|---|---|
| Quiet machine, 1 run | 41.5 to 45.5 s |
| Every core busy, 6 runs | 41.0 to **51.0 s** |

All 35 were carried on as the same opening, and each call ran once and was answered. **At worst 9 s of the 60 is left.**
51 s is the most it should take (50 s, and the first retry 1 s later). If that retry fails at once, the next are at 53
and 57 s, so there are three tries. On a slow network an attempt can be given 15 s, so **one that hangs could use up what is left**.
Told of the drop, or given a 40 s wait, the test fails.

**The user was not asked to change the 60 s or the pings, and neither was changed.** `TunnelPolicyFileTests` still counts
20 + 20 s and three retries of 5 s, 55 s. With the two late looks, that sum is **65 s, more than the wait**. Only its
retries make the difference: the first three come 1, 2 and 4 s apart, 57 s in all. The test was left alone, since to
change it is to decide how much room there should be. The other two it holds still hold with late looks: 25 s is less
than the channel's 30 s, and 50 + 60 s is less than the sandbox's 120 s. If more room is wanted, shorter pings on the
server would give it, with no longer a wait: at 15 + 15 s it notices within 37.5 s. That was not tried.

### A second machine, over Ethernet and Wi-Fi

**2026-12-01, at `43ae16b69`, all eight passed.** The user asked for ai370 to be switched between its two links. It is
the deployment's host and serves on its Ethernet address, so the user chose to move **a test outpost's traffic alone**,
and production's network, firewall and services were not changed. Its sign-in page answered before, between and after
the rows; it was not watched throughout.

- **How.** The published outpost ran on ai370 as an ordinary user. Its hub was `localhost`, never the deployment's name,
  which is production there. A small proxy beside it made each connection from a socket **tied to one link**
  (`SO_BINDTODEVICE`, no root), over the LAN to a stack of its own on the other machine, as above. That machine took
  connections from ai370's two addresses and nobody else. Both programs and everything of theirs were removed.
- **What counted.** As above, the drop and the resume inside the call, on one generation, and one run of it. **And the new
  connection had to come from the other link's address**, as the stack's machine saw it, with the proxy's socket tied to
  that link. ai370's Wi-Fi interface itself sent 62 MB in each of the two copies that moved to it.
- **gap**: what is connected is reset, nothing connects for 4 s, then the other link. **silent**: what is connected goes
  dead with neither end told, and the other link works at once, which is nearer to a link that is lost.

| Call | Switch | Ethernet to Wi-Fi | Wi-Fi to Ethernet |
|---|---|---|---|
| Command (30 s) | gap | back after 7.3 s | back after 7.2 s |
| Command (30 s) | silent | noticed at 22.8 s, back at 45.0 s | noticed at 18.9 s, back at 40.4 s |
| Copy (48 MB) | gap | back after 7.4 s | back after 7.4 s |
| Copy (48 MB) | silent | noticed at 22.8 s, back at 48.6 s | noticed at 21.3 s, back at 49.7 s |

"Noticed" is the relay, and "back" is when the tunnel was carried on. Gap times are how long the relay says it was
paused; silent ones are from the switch. All are from logs, so good to about a second. They fit the limits above (25 s,
and 50 s and a 1 s retry). The copies had 25 ms added each way, so that they lasted. Connecting took 3 ms over Ethernet
and 123 ms over Wi-Fi, once each. Another session's light test rounds ran on the stack's machine meanwhile.

**What it does not show:** how a machine itself reacts to losing a link. Its routes and addresses stayed as they were,
the outpost's own connection was to loopback, and the proxy decided when each link was lost. Nor does it show a
different network, a NAT or the internet: both links are on the same LAN. Voice and a sandbox were not moved.

### Not checked

- A machine whose own link goes down, a change to another network (a phone's hotspot), and a laptop that really
  sleeps. Only an outpost was run on a second machine.
- A new address for the sandbox or voice. A real satellite, microphone, speech model or chat model.
- Whether 60 s and 5 s suit real networks, where dialling and TLS take longer than they did here.
- **A Caddy restart.** Only reloads were run, on stock Caddy rather than the deployment's own build. A deploy may
  restart it.
- A spoken answer given during a pause longer than about 41 s. It also has to fit voice's own speech timeout.
- **Suggested before anything leaves the deployment's machine:** an outpost on a real laptop, through a change from
  Wi-Fi to a hotspot, and one sleep longer than a minute.
