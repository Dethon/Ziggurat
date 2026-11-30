# 07: A turn waits for a paused server, and a new turn does not

**What to build:** A new call in a running turn waits, unsent, for a paused tunnel and is then sent once. A turn that starts during a pause runs without that server, and a later turn gets it back. Nothing is left waiting on a server that has gone. See the spec's "Who sees which state" and "The agent during a pause".

**Blocked by:** 03: A lost call says only what is known; 05: A running call survives a dropped connection

**Status:** done

- [x] Every row of the spec's table is tested. Existing exchanges and new bytes on the same opening wait. Lookups, new pages, Lemonade, outpost lists and operator commands treat it as not connected. Revocation still finds it. Nobody who watches the registry sees an event, and `Closed` is not cancelled.
- [x] A streamed exchange that was already open (a browse page's WebSocket, or a Lemonade reply) survives a pause and continues on the same connection pool.
- [x] A model's new tool call and a mount's new call both wait for the tunnel and are sent once it resumes. The server counts one run each. With no tunnel involved, nothing waits.
- [x] If the opening closes while such a call waits, the answer is "not sent, nothing was done". If the turn is stopped, the server never receives the call, even after it resumes. A drop just after the wait is an unknown outcome if the tunnel then closes.
- [x] A turn that starts during a pause names the server as offline and waits for nothing. A worker started then does the same. A later turn that finds it connected has it back **with the same generation**.
- [x] A tunnel that pauses during a session build, at each of dial, tools, prompts, skills and mounts, costs that session only that server, which is named as offline. This holds for outposts and household servers. The next turn that finds it connected has it back.
- [ ] **Not met as written:** the session is built within the 10 s bound. True of the dial, and of any drop the relay has noticed. See Comments.
- [x] A server left out because of a pause counts as offline in the session's reach, so the same generation never makes the session look unchanged. A test resumes the server **before** the next turn and fails first because that turn reuses the session without it. This holds for household servers and outposts, and for turns, workers, app asks and `ViewerRegistry`. A session that reached everything is still reused; a test counts the builds.
- [x] The same holds for an outpost whose dial times out in a silent drop **before the relay notices it**. Once its tunnel has paused and resumed under the same generation, the next turn has it back. A resume never rebuilds a session that reached everything.
- [x] A server that fails while its tunnel stays connected behaves as it does today. In particular, an outpost whose dial failed, with no resume since, is not tried again in that session (ADR 0027).
- [x] A voice turn that waits for a paused server can still be stopped, and goes on once the wait ends.
- [x] Calls from a sandbox command to a mount on another paused server wait as well, within the daemon's own bound.
- [x] `own-servers.md`, `outpost.md` and `tunnel.md` state the rules.

## Comments

**The 10 s bound.** A build gives a server up as soon as the relay knows its tunnel dropped, and that takes up to 20 s
for a silent drop. The dial has its own 10 s bound. The later steps (tools, prompts, skills, mounts) have none, so a
silent drop during them can hold the build for about 20 s. A 10 s limit on those steps would also fail a server that
is slow and still connected, and the same ticket says that such a server behaves as it does today.

**Bugs found while doing it:**

- **A server replaced by a newer tunnel could look offline for a moment.** Since 06 the relay registers a tunnel
  before its connection begins, and the first version here called that "not connected". Reproduced at the mux
  before it was fixed (`ATunnelWhoseConnectionHasNotBegun_IsNoPausedOne`).
- **Half a server could be kept.** A failed skill or mount read is only left out. If it failed because the tunnel went,
  and the build's own token had not been cancelled yet, the session got tools without mounts. Reproduced with a fake
  opening. The build now asks the tunnel itself (`went()` in `McpClientManager.ReachAsync`).
- **`ViewerRegistry.IsStaleAsync` compared the wrong way round**, once the comparison had a direction. It could not
  matter there, because that registry never includes outposts.

**Turns, workers and app asks share `McpAgent`'s one session build.** The tests drive turns, and nothing separate for
workers or app asks. `ViewerRegistry` has its own. Stopping is tested by cancelling a whole turn's token, not
through a satellite.

**Checks.** All 24 rules broken on purpose are caught. Three more got through at first: a missing test (the half
server), a rule that had been broken wrongly, and a wait for a client's disposal that makes no difference, so it is
now simply waited for. 60 more random-cut seeds passed with every core busy, as did 8 runs of all the tunnel tests.
Those cover 06's final mux too, which had run only the three standard seeds.
