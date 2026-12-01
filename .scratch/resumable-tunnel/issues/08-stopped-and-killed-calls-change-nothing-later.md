# 08: A stopped or killed call changes nothing later

**What to build:** A request that had not arrived when its caller gave up never takes effect after a resume. A command that Stop could not reach ends once its server hears of it or its wait runs out. Sandbox commands keep their rule: **a killed command commits nothing**. See the spec's "The wire" (withdrawing) and "Timeouts inside a paused tunnel".

**Blocked by:** 05: A running call survives a dropped connection

**Status:** done

- [x] When the end that opened a stream closes or resets it, its undelivered `Data` is emptied in place, so the counts do not change. A test covers data that never arrived, data that arrived without its ack, and a request that arrived in part. In none of them does a request run after its caller gave up.
- [x] The other end's data is never withdrawn. A server that writes its whole answer and closes straight away, just before a cut, still delivers all of it.
- [x] Pressing Stop on a call whose request never arrived means it never runs. Pressing Stop on a running `fs_exec` during a pause kills the whole process tree as soon as the tunnel resumes. If it never resumes, the tree is killed when the server's own wait ends. Both use the real outpost.
- [x] A command whose own timeout passes during a pause is killed then, and its result arrives after the resume.
- [x] **On the real sandbox image**, a command's write to a mount is still undelivered when the tunnel drops and the command times out during the pause. After the resume, the write was not made. The same test uses a rename, a delete and an action, and a command killed by Stop.
- [x] Work past the bridge's gate before the drop finishes and is in the change log, as today. A write that completed normally is never withdrawn, including one whose answer was still on its way back.
- [x] After Stop, the agent refuses that command's mount operations at once, whatever state the tunnel is in.
- [x] `tunnel.md` and `sandbox.md` state the rules, including how long a stopped command on an outpost can keep running: until the outpost notices the drop (about 40 s at most), plus 60 s.

## Comments

**The spec's rule was not enough.** A killed command's change could still be made after a resume in three ways:

1. **Its request waited in the tunnel.** Reproduced for a write, a rename, a delete and an action. The spec's rule
   fixes this: the end that opened a stream empties what had not arrived (`TunnelMux.Withdraw`).
2. **Part of its request waited in the loopback connection.** While a tunnel takes no more, the forwarder stops
   reading, and the connection's end waits behind its unread bytes, where nothing sees it. After a resume it sent
   the rest. **Reproduced at 1 MB and 2.5 MB with the spec's rule already in place.** The forwarder now sends the last
   chunk in hand only when nothing on the connection is unread (`ReadAhead`). A first version read 6 MiB ahead
   instead. It depended on timing, and a direct test showed it sending whole requests.
3. **Its daemon outlived it.** On the real image, a command that timed out while its tunnel was down still had its
   daemon 60 s later. A process waiting on the mount cannot be killed, so the unit was waiting for it, and it for its
   request (up to 120 s). Sealing holds back only new requests, so that one would have been sent by a resume.
   **What was seen is the daemon still running. The late change follows from the code and was not seen.** A daemon
   that cannot say its command was killed now exits.

**A change the agent has begun is still finished and logged.** The daemon's long wait was what made sure of that.
The bridge's route no longer ends a change when its request does (120 s at most), and `exec` revokes the token and
then waits for changes being made before it reports. **Through the gateway this already held, by luck:** it does not
hear one back-call hang up, only its whole tunnel close. A request made straight to the route was cancelled, which a
test reproduced. An action is not waited for: it may run for half an hour.

**How it was checked.**

- Every bridge case has a twin whose caller stays, and whose change is made exactly once.
- Two of the tests passed before the fix: a tool call, and an outpost's command, each stopped before it arrived. Both
  servers were told of the request and its end together, and did not run it. The rule now makes sure of that.
- All 14 rules broken on purpose are caught. Four got through at first: emptying every stream's data, a kept size
  that never went down (the tunnel would in time take no more), a queue that counted below zero, and a forwarder that
  held nearly all of what a fast client wrote (5.7 MB of 128 MB sent on, against 124.7 MB).
- The real image tests passed twice, 4 of 4, with base-sdk and the sandbox built from this branch by hand.
  **`EnsureImageAsync` trusts a saved timestamp, not the image.** Every checkout shares the `:latest` tags, so it can
  skip a build that is needed after another checkout has built the same tag. Not changed here.
- 60 new random-cut seeds passed with no added load. **Not yet run with every core busy.** Another session was measuring
  on the same machine.

**After a review, and the first runs with every core busy:**

- **A bug that this ticket added, now fixed.** Withdrawing also ran over a tunnel that had not dropped, so an opener
  that wrote and ended its stream at once lost whatever was still queued. With no drop at all, **0 of 102,400 bytes
  arrived**. Every test of it here paused the tunnel first. Now only a pause withdraws anything: as it starts, for a
  stream that had already ended, and at once for one that ends during it (`TunnelMux.WithdrawEnded`). Nothing is lost
  over a tunnel that stays connected, and what was given up just before a drop is still never delivered after it.
- **One `ReadAheadTests` case failed, 1 run in 4 with every core busy.** The test let the stream move as soon as the
  client had closed, and the close may not have arrived. Measured side by side under load, 20,000 tries each: sent
  whole 5 times when the stream moved at once, and never when it moved 60 ms later (under 1% by chance). An earlier
  probe with the same wait found none in 5,665. In 4 of the 5 the hang-up had not arrived when the last chunk was sent.
  In the fifth it had by the time it was looked at, just after the code's own check, so it probably arrived in
  between, but that is not shown. **The code was not changed**, beyond saying that it goes by a hang-up that has
  reached it. The test now waits first.
- **Comments** in `daemon.rs` and `served.rs` still said that the daemon only seals itself.
- **Checks.** All 10 rules of the new version broken on purpose are caught. 60 random-cut seeds passed with every core
  busy, on the code before this fix.
- **One more of the tests' own, 1 run in 10 with every core busy** (`WhatItsOpenerGaveUp_MakesRoom`). Withdrawing makes
  room, which can wake another stream before the first one's close is queued. Nothing says which of two streams goes
  first. Holding the close back 100 ms made the old test fail 2 times in 2, and the new one passes. The new one takes
  either order, and checks which stream each message is for.

