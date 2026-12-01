# 10: A transfer survives a pause

**What to build:** A large request or answer that is cut partway finishes after the resume, whole and once. Today Kestrel would abort a half-sent request body after about 6 s, however well the tunnel waits. See the spec's "Timeouts inside a paused tunnel".

**Blocked by:** 05: A running call survives a dropped connection

**Status:** done

- [x] **Met differently:** the bodies are plain uploads to a listener of the server's, not tool calls, and the failures before the change were a dropped connection and a `502`, not Kestrel's message. See Comments.
      As written: a test cuts a tool call's request body in the middle, pauses for longer than Kestrel's grace and resumes. It fails first with Kestrel's "data arriving too slowly", then passes with one run and the same bytes.
- [x] The same is tested for a sandbox command's write to a mount, with a body cut in the middle. Its route has three Kestrels: the server's back-call port is a plain TCP pipe, then the gateway's and the agent's bridge route each read the body. The bridge route turns the limit off **for its own requests only**, and only after its call token is accepted.
- [x] `MinRequestBodyDataRate` is off on tunnelled servers' listeners (extra listeners included) and on the gateway's. A server that is dialled, and the agent's other routes, keep it. The host sets it once, so no server sets its own, and a server's own Kestrel settings still apply.
- [x] Large answers cut in the middle arrive whole after a full 60 s pause, both as one large write and as many small ones. If Kestrel's response limit ends one, that limit is turned off in the same places, and the spec's table gains the measurement.
- [x] Copying a file larger than the buffer between a tunnelled mount and another mount survives cuts in both directions. The copy's bytes match the source's, and memory at both ends stays within the spec's limits.
- [x] A body that keeps stalling still ends: when its tunnel closes, or at its caller's own timeout.
- [x] The test that needs real time is one case in the heavy collections. The rest use the injected clock.
- [x] `mcp-hosting.md` and `tunnel.md` say where the limit is off and why.

## Comments

**The ticket and the spec had the danger the wrong way round.** Kestrel's limit is on the average: 240 bytes a second
after a 5 s grace. A 16 MB half of an upload is ahead for hours, so the first version of the test, with large bodies
only, passed with no change made. What a pause ends is a **small** request: for a minute, one with less than about
14 KB of its body there. Uploads with 100 bytes of their body, and with none, failed at the server (the connection was dropped)
and through the gateway and bridge route (`502`). They pass now. The spec's table has the new measurements. The
first box says that the test failed with Kestrel's own message. It did not: it saw only those two errors.

**Large answers needed no change.** After 60 s, 32 MB in one write and in 1 KB writes finished with the default
limits, the 1 KB writes through the gateway as well. By the time an answer can stall, far more of it has been written
than a minute costs.

**The bridge reads nothing of a body before its token is accepted.** `action` had its JSON read first, by its
parameter. It now reads it itself, and a body that is not JSON is still a 400.

**Real time.** One case pauses for a real 60 s, with everything cut at once. The others wait for what they test. None
uses an injected clock, because Kestrel's cannot be injected.

**Two failures of the copy test were its own fake disk.** It gave the whole file as one chunk (a request over Kestrel's
30 MB), and read its bytes back as UTF-8. The wrong hash was the same in all four runs, and was the hash of the
source as UTF-8, so the tunnel had carried what it was given. With that fixed, 32 MB copies both ways are byte for
byte right across repeated cuts. Each end held less than 4 MiB + 128 KiB of sent data. A copy sends one 350 KB request at a
time, so it does not reach the 4 MiB limit. `TunnelWireTests` covers the limit itself.

**Checks.** All seven rules broken on purpose are caught. One was first caught only because the broken code crashed,
so it was broken again properly. The two memory limits are caught by `TunnelWireTests`, not by the copy. The wider
tests passed: 2,330, with 11 skipped and E2E left out.

**After a review:** the 60 s test still passed with the bridge route's limit put back, and only a unit test noticed.
The likely reason, which I did not check, is that the gateway's client gathers a few KB before it sends any on, so the
agent's route had no body to wait for. A 12 KB body with 8 KB sent reaches it, and **the 60 s test alone now catches
that rule**.

