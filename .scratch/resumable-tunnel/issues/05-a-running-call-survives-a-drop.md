# 05: A running call survives a dropped connection

**What to build:** The tracer bullet. A tool call is running on a tunnelled server when its connection is cut. The server reconnects, the call finishes and its answer reaches the agent. It ran once, on the same opening and the same generation. See the spec's "The wire", "Resuming" and "Pausing and closing".

**Blocked by:** 04: A stream nobody reads holds up only itself

**Status:** ready-for-agent

**Do not deploy this ticket before 06 to 10.** They decide who may resume, keep turns and channels from waiting on a paused server, stop late writes, and let uploads finish.

- [ ] A shared test link between server and hub can abort both sides, go silent without closing, cut after a given number of bytes, and pass on a clean close with no reason. Later tickets use the same one.
- [ ] A test holds a counting tool open, cuts the link, lets the server return and releases the tool. It fails first as "went offline". It then passes, with one run, the real answer and the same `Generation`. It is repeated for each kind of cut.
- [ ] A resume sends its id and count as its first message, after a header that says only that one follows. The relay verifies the credential before it waits for that message, and waits 10 s at most. A missing or unreadable message closes that socket and touches no opening.
- [ ] One module counts messages, keeps unacknowledged ones, sends acks and moves between sockets. `TunnelMux` uses it, and streams do not know about sockets.
- [ ] Both directions start counting after `admitted`. A message cut in the middle is not counted. Acks and `resumed` are not counted, but `keys` is.
- [ ] 4 MiB of unacknowledged messages makes `Open` and `Data` wait; closes, resets, credits and `keys` never wait. Past 8 MiB in all, the tunnel is closed as a protocol violation. An idle tunnel still acknowledges, so what it keeps empties.
- [ ] The relay stops the old socket's reader **before** reading its own count. A test resumes while the relay still believes the old socket is alive, with messages on their way, and nothing is handled twice.
- [ ] A resume whose answer was lost can be repeated with the same counts. If two resumes race, the newest socket wins and the other's end changes nothing. A server whose old socket ends late does not pause the new one.
- [ ] An opening outlives the request that carried its socket. The relay and `TunnelClient` own theirs across sockets, and everything is disposed once it closes. A test shows that neither end keeps openings, streams or timers after many drops.
- [ ] Both ends wait `Resume.Wait` from when they notice the drop, on the injected clock. The server retries from 1 s up to 5 s while it waits, then uses today's backoff. When a wait ends, its streams end as they do today.
- [ ] `resumeWait` (1 min), `resumeRetryAtMost` (5 s) and the relay's ping interval and timeout for protocol 2 (10 s each) are new settings in `Domain/tunnel.json`. `keepAlive` and `keepAliveTimeout` stay at 20 s, for servers and for protocol 1. An outpost running without that file has the same defaults. `TunnelPolicyFileTests` checks them, and that the server's detection plus the wait is below the sandbox daemon's 120 s.
- [ ] The relay uses the 10 s pings only for a tunnel that offered protocol 2. A protocol 1 stream left unread for longer than 10 s + 10 s keeps its tunnel open.
- [ ] A seeded random-cut test, as the spec's "Testing Decisions" describes, passes with many seeds, including while every core is busy. The seeds and the number of runs go under Comments.
- [ ] Pauses and resumes are logged at both ends, with the opening, how long the pause lasted and how many messages were resent. No id, credential or payload is logged.
- [ ] `tunnel.md` states the contract, and `CONTEXT.md` gains the paused state.
