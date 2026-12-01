# 05: A running call survives a dropped connection

**What to build:** The tracer bullet. A tool call is running on a tunnelled server when its connection is cut. The server reconnects, the call finishes and its answer reaches the agent. It ran once, on the same opening and the same generation. See the spec's "The wire", "Resuming" and "Pausing and closing".

**Blocked by:** 04: A stream nobody reads holds up only itself

**Status:** done

**Do not deploy this ticket before 06 to 10.** They decide who may resume, keep turns and channels from waiting on a paused server, stop late writes, and let uploads finish.

- [x] A shared test link between server and hub can abort both sides, go silent without closing, cut after a given number of bytes, and pass on a clean close with no reason. Later tickets use the same one.
- [x] A test holds a counting tool open, cuts the link, lets the server return and releases the tool. It fails first as "went offline". It then passes, with one run, the real answer and the same `Generation`. It is repeated for each kind of cut.
- [x] A resume sends its id and count as its first message, after a header that says only that one follows. The relay verifies the credential before it waits for that message, and waits 10 s at most. A missing or unreadable message closes that socket and touches no opening.
- [x] One module counts messages, keeps unacknowledged ones, sends acks and moves between sockets. `TunnelMux` uses it, and streams do not know about sockets.
- [x] Both directions start counting after `admitted`. A message cut in the middle is not counted. Acks and `resumed` are not counted, but `keys` is.
- [x] 4 MiB of unacknowledged messages makes `Open` and `Data` wait; closes, resets, credits and `keys` never wait. Past 8 MiB in all, the tunnel is closed as a protocol violation. An idle tunnel still acknowledges, so what it keeps empties.
- [x] The relay stops the old socket's reader **before** reading its own count. A test resumes while the relay still believes the old socket is alive, with messages on their way, and nothing is handled twice.
- [x] A resume whose answer was lost can be repeated with the same counts. If two resumes race, the newest socket wins and the other's end changes nothing. A server whose old socket ends late does not pause the new one.
- [x] An opening outlives the request that carried its socket. The relay and `TunnelClient` own theirs across sockets, and everything is disposed once it closes. A test shows that neither end keeps openings, streams or timers after many drops.
- [x] Both ends wait `Resume.Wait` from when they notice the drop, on the injected clock. The server retries from 1 s up to 5 s while it waits, then uses today's backoff (from 5 s up, since ticket 11). When a wait ends, its streams end as they do today.
- [x] `resumeWait` (1 min), `resumeRetryAtMost` (5 s) and the relay's ping interval and timeout for protocol 2 (10 s each) are new settings in `Domain/tunnel.json`. `keepAlive` and `keepAliveTimeout` stay at 20 s, for servers and for protocol 1. An outpost running without that file has the same defaults. `TunnelPolicyFileTests` checks them, and that the server's detection plus the wait is below the sandbox daemon's 120 s.
- [x] The relay uses the 10 s pings only for a tunnel that offered protocol 2. A protocol 1 stream left unread for longer than 10 s + 10 s keeps its tunnel open.
- [x] A seeded random-cut test, as the spec's "Testing Decisions" describes, passes with many seeds, including while every core is busy. The seeds and the number of runs go under Comments.
- [x] Pauses and resumes are logged at both ends, with the opening, how long the pause lasted and how many messages were resent. No id, credential or payload is logged.
- [x] `tunnel.md` states the contract, and `CONTEXT.md` gains the paused state.

## Comments

**Done 2026-11-30.** What later tickets build on:

- **`TunnelMux` is connected, paused or closed**, and `ResumeAsync` moves it to another socket. `OpenTunnel` has
  `IsPaused`, while `IsOpen` still means "not closed". **`Find` still returns a paused opening**; 07 changes that.
- **`TunnelRelay.KeepAsync` holds an opening until it closes**, whatever request carried it. `TunnelClient` holds its
  own `Opening`.
- **`Stopping` moved here from 06.** Without it, a server that stopped normally was paused for 60 s, which raced the
  tests that wait 60 s for a tunnel to close: three failed, and the tunnel tests took 3 min 52 s. They now take
  14 s. It is sent from `ApplicationStopping`, because Kestrel stops before the hosted services and waits for
  running calls. Before this, stopping a server with a call running took over 15 s.
- **The resume message also carries an attempt number**, which the spec did not have. An attempt that was slow to
  arrive would otherwise take the tunnel back from a newer, live connection.
- **An attempt to resume has 15 s**, from dialling to the relay's answer. The spec did not say this. On a network
  that has gone, a dial can take longer to fail than the tunnel waits.

**Random cuts.** Each seed has 8 workers (requests both ways, two-way streams, and streams given up partway) and goes
on until there have been at least 30 cuts. The first three seeds had 31 to 34 cuts and 248 to 401 requests.
**A first version had only 1 to 4 cuts a seed, so its passes meant little.**

| Seeds | Machine | Passed |
|---|---|---|
| 100 to 199 | no added load | 100 of 100 |
| 200 to 259 | every core busy | 60 of 60 |
| 300 to 359, after `Stopping` | every core busy | 60 of 60 |

The seed sets what each worker does but not exactly where a cut lands, so running a seed again may not repeat a
failure. `TUNNEL_SEEDS=1-100` chooses the seeds.

**13 rules were each broken on purpose.** Four got through at first, and all 13 are now caught:

- **Counting before the old reader has stopped** would let a message be handled twice. Random cuts did not hit it in
  the one run made of that check. A test now holds the reader partway through a message.
- **A timer that runs out just after a resume** now has a test whose timers fire late.
- **Old streams kept beside a new tunnel's** now have a test. Its first version passed on the broken code: it
  waited up to 60 s, and the tunnel's own 60 s wait closed the old stream by then.
- **Protocol 1's slower pings** were tested already. The check had changed only the timeout, so no ping was sent.

One other result looked wrong: a timer not let go failed four tests, where one was expected. Run alone, it failed
only that one. The likely cause is test processes left over from earlier checks that timed out, because the script
stopped only `dotnet test` and not its children. It now stops them all.
