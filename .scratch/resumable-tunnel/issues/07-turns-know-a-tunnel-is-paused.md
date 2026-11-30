# 07: A turn waits for a paused server, and a new turn does not

**What to build:** A new call in a running turn waits, unsent, for a paused tunnel and is then sent once. A turn that starts during a pause runs without that server, and a later turn gets it back. Nothing is left waiting on a server that has gone. See the spec's "Who sees which state" and "The agent during a pause".

**Blocked by:** 03: A lost call says only what is known; 05: A running call survives a dropped connection

**Status:** ready-for-agent

- [ ] Every row of the spec's table is tested. Existing exchanges and new bytes on the same opening wait. Lookups, new pages, Lemonade, outpost lists and operator commands treat it as not connected. Revocation still finds it. Nobody who watches the registry sees an event, and `Closed` is not cancelled.
- [ ] A streamed exchange that was already open (a browse page's WebSocket, or a Lemonade reply) survives a pause and continues on the same connection pool.
- [ ] A model's new tool call and a mount's new call both wait for the tunnel and are sent once it resumes. The server counts one run each. With no tunnel involved, nothing waits.
- [ ] If the opening closes while such a call waits, the answer is "not sent, nothing was done". If the turn is stopped, the server never receives the call, even after it resumes. A drop just after the wait is an unknown outcome if the tunnel then closes.
- [ ] A turn that starts during a pause names the server as offline and waits for nothing. A worker started then does the same. A later turn that finds it connected has it back **with the same generation**.
- [ ] A tunnel that pauses during a session build, at each of dial, tools, prompts, skills and mounts, costs that session only that server. The session is built within the 10 s bound and the server is named as offline. This holds for outposts and household servers. The next turn that finds it connected has it back.
- [ ] A server left out because of a pause counts as offline in the session's reach, so the same generation never makes the session look unchanged. A test resumes the server **before** the next turn and fails first because that turn reuses the session without it. This holds for household servers and outposts, and for turns, workers, app asks and `ViewerRegistry`. A session that reached everything is still reused; a test counts the builds.
- [ ] The same holds for an outpost whose dial times out in a silent drop **before the relay notices it**. Once its tunnel has paused and resumed under the same generation, the next turn has it back. A resume never rebuilds a session that reached everything.
- [ ] A server that fails while its tunnel stays connected behaves as it does today. In particular, an outpost whose dial failed, with no resume since, is not tried again in that session (ADR 0027).
- [ ] A voice turn that waits for a paused server can still be stopped, and goes on once the wait ends.
- [ ] Calls from a sandbox command to a mount on another paused server wait as well, within the daemon's own bound.
- [ ] `own-servers.md`, `outpost.md` and `tunnel.md` state the rules.
