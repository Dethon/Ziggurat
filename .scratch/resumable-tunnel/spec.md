# A tunnel that survives a dropped connection, and cheaper mount discovery

Status: ready-for-agent

## Problem Statement

Today every household's server runs on the same machine as the agent, so its tunnel hardly ever drops.
That will change. Once servers and outposts sit behind home routers, Wi-Fi and laptops, tunnels will drop
for a few seconds at a time, and a proxy reload may cut them too (not checked until ticket 11).

A drop of one second costs as much as a machine being switched off. The tunnel's end resets every stream
in it, so a command that has run for twenty minutes is killed, an approval someone is reading is lost, and
a sandbox command loses its mounts. The server is usually back a second later, but as a new generation
that the running turn may not use.

One fault already on master matters more once drops are common. `McpFileSystemBackend` answers every
transport failure with "the operation was not done". If the connection dropped mid-call, it may have been
done, so a model that believes the message may run a command twice.

Separately, each session build asks every filesystem server for `tools/list` twice, then for
`resources/list` and one `resources/read` per mount. Over a real network, each of those is a round trip
somebody waits for.

## Solution

**A tunnel can be resumed.** When its WebSocket drops, both ends keep its streams and wait up to 60 s. The
server reconnects, each end says how many messages it has received, and each resends only what the other
lacks. It is the same opening with the same generation, so nothing inside the tunnel sees anything but a
delay. No call is retried, so none runs twice. MCP, the call-token gate and the tools do not change.

While its tunnel is **paused**, a server's running calls wait. A new call in a running turn waits **unsent**
until the tunnel resumes. A turn that starts meanwhile treats the server as offline.

**Mount discovery asks for less.** One `tools/list` per server serves the whole session build. New servers
send their mount descriptors with the connection itself, in an extension of `server/discover`. Older
servers are still read through their resources.

## User Stories

1. As a person, I want a long command to survive a short drop, so that I do not lose its work.
2. As a person, I want a command never to run twice because of a drop, so that resuming is safe.
3. As a person, I want an approval I am reading to survive a drop, so that my answer still counts.
4. As a person, I want a new call to wait for a server that is coming back, so that a drop between two calls does not fail the second.
5. As a person, I want a call that was never sent to say so, so that I know nothing happened.
6. As a person, I want a call lost while running to say its outcome is unknown, so that nobody repeats it blindly.
7. As a person, I want Stop to cancel a call whose request never arrived, so that it does not start later.
8. As a person, I want a running command I stopped during a drop to end once its server hears of it or its wait runs out, so that it cannot run on for long.
9. As a person, I want a command killed during a drop to change nothing afterwards, so that a late write cannot undo what I was told.
10. As a person, I want my next turn not to wait for a machine that may be gone, so that replies stay quick.
11. As a person, I want a server that was paused when my turn started to be back on a later turn, so that one drop does not remove it from the conversation.
12. As a person, I want a file copy to survive a drop, so that large files need not start again.
13. As an owner, I want revoking a credential to end a paused tunnel on the agent at once, so that the wait is no way round revocation.
14. As an owner, I want only the same running server, with the same valid credential, to resume its tunnel, so that nobody else can take over its calls.
15. As the operator, I want planned restarts to end tunnels at once, so that nothing waits for a server that said it was stopping.
16. As the operator, I want new and old agents and servers to work together, so that households can upgrade when they like.
17. As the operator, I want pauses and resumes logged with how long they lasted, so that I can tell whether the wait is right.
18. As the operator, I want each stream's and tunnel's memory bounded, so that a slow or hostile server cannot exhaust the agent.
19. As a person on a distant server, I want my session to start with fewer round trips, so that the first reply comes sooner.

## Implementation Decisions

### What the user decided (2026-11-30)

- The work is **tunnel resume only**. Background jobs are out of scope (below).
- A dropped tunnel waits **60 s**, outposts included.
- A new call in a running turn **waits unsent, then is sent once**. A new turn does not wait. This holds for
  voice turns too, so one may be silent for up to about a minute while it waits.

### Vocabulary

- A tunnel **opening** is still one generation. It is **connected**, **paused** (no WebSocket, still
  resumable) or **closed**. Only closing cancels `Closed` or ends streams.
- A resume continues an opening. A fresh open starts a new one, and a fresh open by the same server closes
  its old opening as `Replaced`, paused or not.
- ADR 0012 is unchanged. It ties a tool set to a generation because a reconnect can reach a different
  server process. The resume id lives only in both processes' memory, so a resume always reaches the same one.

### The wire

All of this is **protocol 2**, negotiated per opening. The server offers it on the upgrade
(`X-Ziggurat-Tunnel-Protocol: 2`). A relay that takes it adds `Resume(Id, Wait)` to `TunnelAdmitted`, and
that field's presence turns it on at both ends. With an old peer at either end, the wire and behaviour are
today's, apart from the offer header, which an old relay ignores. Flow control and resume are one version and **ship together**.

- **Messages are counted, not numbered.** A WebSocket delivers in order, so each end counts the messages it
  sent and the ones it finished handling. In each direction the count starts after `admitted`. Streams'
  frames, credits and `keys` count, so a key still arrives before the call signed with it. `admitted`,
  `resumed` and acks do not count. A message cut halfway was not received, so it does not count either.
- **Each end keeps what it sent until it is acknowledged.** An ack is a running total, sent after a set
  number of bytes or a short delay, whichever comes first. What is kept is bounded at 4 MiB per end.
  `Open` and `Data` wait for room. `Close`, `Reset`, credits and `keys` never wait, because waiting for room
  could stop the very messages that free it. They are small and normally few: one close or reset per
  stream, credits as data is read, and `keys` when a key rotates. **Nothing is ever dropped, merged or
  replaced to make room**: an unacknowledged message may already have arrived, so replacing an older `keys`
  with a newer one could lose the newer one. A peer that never acknowledges could still make them grow, so
  past a hard limit of 8 MiB in all the tunnel is closed as a protocol violation.
- **Each stream has its own window**: 2 MiB, the most a stream can hold today. Reading grants more through
  credits. A peer that overruns the window has broken the protocol, and its tunnel is closed. A stream nobody
  reads now holds up only itself, not its whole tunnel.
- **The reader never waits for another stream, a local reader or a send.** Acks and credits go out through
  one writer. Without this rule, an unread stream blocks acks, a full buffer blocks writes, and both ends
  can wait on each other for good.
- **The end that opened a stream withdraws undelivered bytes when it closes or resets it.** Its buffered
  `Data` messages are emptied but kept, so the counts still agree. If they had arrived, the peer's count
  skips them. If they had not, the peer gets nothing to act on. In HTTP the opener is the client, and a
  client that hangs up no longer wants its request. The other end's `Data` is never withdrawn, because a
  server may close right after writing its whole answer.

One module holds the counting, the buffer, the acks and the swap from one socket to the next. `TunnelMux`
uses it in place of a raw `WebSocket`, and streams do not know that it exists.

### Resuming

1. The server opens a WebSocket with its credential and name as always. `X-Ziggurat-Tunnel-Resume: 1` says
   that its first message will be `resume(Id, Received)`. **The id and the count are never headers**: a proxy
   may write request headers in its error log, and it is not certain to hide one it does not know.
2. The relay **verifies the credential with the accounts service, as on every open**, and only then waits for
   that message, for 10 s at most. If it is missing or unreadable, the relay closes that socket and touches
   no opening. Otherwise it finds the opening by its id (compared in fixed time). The credential id,
   household, server name and `Home` must all match, and the counts must be ones the relay can resume from.
3. If the relay still believes the old socket is alive, it aborts it and **waits for its reader to stop
   before reading its own count**. A message handled after the count was taken would be delivered twice.
4. Under the opening's lock, the relay checks that it has not closed, attaches the socket and answers
   `resumed(Received)`. Each end drops what the other has and sends the rest in order.

- **A lost answer is safe.** Only a peer's count trims what is kept, so the server can repeat the same resume.
  The newest socket wins.
- **If an id is unknown, closed or mismatched, or its counts are impossible**, the relay admits a fresh
  opening on the same socket. The server ends every stream of the old one before it takes any of the new.
  Counts are checked for overflow and range before use.
- **A credential refused as `Revoked`, `Suspended` or `Unknown`** closes any opening that this very credential
  opened. The relay compares the credential itself, in fixed time, because it has not read the id yet. No
  other credential ever closes an opening this way, and neither does `AnotherServer`, because that credential
  still works for its own server.
- **Accounts not answering** (`Unverified`) changes nothing. The opening stays paused and the server retries.
- The id is 256 random bits, kept only in memory. It is never logged, never in a URL and never enough
  without the credential.

### Pausing and closing

- **Only a known ending closes an opening at once**: a refusal's reason, `Replaced`, `Revoked`, `Suspended`,
  `Restarting`, a protocol violation, or the new **`Stopping`**, which a server sends when its host stops
  gracefully. Anything else pauses it, **including a clean close without one of these reasons**, because a
  proxy that reloads may send one. A status code alone never decides: `Restarting` uses 1001, and a
  proxy may too.
- A crashed server says nothing, so its running calls wait out the 60 s unless it reconnects, which replaces
  its opening at once.
- **The opening outlives the request that carried its first socket.** Today that request owns the mux. An
  owner in the relay now holds it, and the server's `TunnelClient` keeps its own across reconnects.
- Each end starts its own 60 s wait when it notices the drop, on the injected `TimeProvider`. The relay sends
  the length in `Resume.Wait`, so the ends agree on the length even though they start at different times.
- **While paused, the server retries after 1 s, backing off to 5 s at most**, until its wait ends. Then
  today's backoff applies, **from the 5 s it had reached** (decided on 2026-12-01, ticket 11). Both values are in `Domain/tunnel.json`.
- **Revocation and suspension find paused openings.** They stay in the registry, and the listener closes them
  at once, even during a resume. A disconnected server cannot be told, so a command it is running may last
  until its own wait ends.
- When the agent stops, it also closes paused openings.

**The relay pings protocol 2 tunnels every 10 s and waits 10 s for the answer.** It then notices a silent drop
within about 20 s. The channel health check gives up after 30 s, so with today's 20 s + 20 s it could
reconnect and lose a pending approval **before the relay knew the tunnel had dropped**. A test holds the
relay's detection below that bound. The two values are settings of their own in `Domain/tunnel.json`. The
relay uses them only for protocol 2, which it knows from the offer before it accepts the socket. A
protocol 1 tunnel keeps 20 s + 20 s: it cannot resume, and its reader can be too busy with a full stream to
answer a ping quickly.

The server keeps 20 s + 20 s, because it cannot know the relay's version before it connects. It therefore
notices a silent drop within about 40 s. The worst case, 40 s plus its 60 s wait, stays below the sandbox
daemon's usual 120 s limit. The relay may start its wait up to 40 s earlier than the server, which still
leaves the server at least 20 s to reconnect after a silent drop. Ticket 11 measures real ones.

### Who sees which state

| Asks | Paused counts as |
|---|---|
| `OpenTunnel.Closed`, `McpServerEndpoint.Offline`, streams and pooled connections | still open |
| `OpenTunnel.OpenStreamAsync`, `RelayHandler`, `TunnelLink` (back-calls) | still open; bytes wait within the limits |
| `TunnelRegistry.Open` and `OpenedWith`, for revocation and suspension | still there |
| `Find`, `FindHome`, `StreamsTo`, `IOutposts.Live`, `TunnelListing`, the key commands | not connected |
| `WatchAsync` (channels, outpost events) | no event |

So existing exchanges continue, while new pages, Lemonade requests and operator commands fail at once as
they do today. `CurrentTunnelStreams` keeps its pool, because it is for the same opening.

### The agent during a pause

- **A new model call waits before it is sent.** The relayed endpoint offers one wait that ends when its
  opening is connected, when the opening closes, or when the turn is cancelled. `QualifiedMcpTool` and
  `McpFileSystemBackend` both await it before they call. If the opening closes, the answer is "not sent,
  nothing was done". If the turn is cancelled, nothing was sent. A drop just after the wait is an ordinary
  call in flight.
- **Failures say only what is known.** A call that had started and then lost its tunnel has an **unknown
  outcome**, for mounts as for tools. For a mount operation that can change something, the hint says to check
  before repeating it. The code stays `transient_dependency`, and the rule that the model must not promise
  to retry stays.
- **A session build never waits out a pause or fails because of one.** If a tunnelled server pauses or closes
  at any step (dial, tools, prompts, skills, mounts), that server is left out and named as offline. The step
  is bounded by the existing 10 s handshake limit, and the rest of the session is built. A server that fails
  while its tunnel stays connected follows today's rules.
- **A server left out because of a pause counts as offline in the session's reach.** `McpAgent` compares
  what two turns *looked up*. A resume keeps the generation, so without this the next turn would see no
  change and reuse the session **without that server for the rest of the conversation**. Counted as offline,
  it makes the next turn that finds it connected build a new session. This holds for household servers
  and outposts.
- **The same holds when the pause is noticed only after the build.** A dial gives up after 10 s, but a silent
  drop can take 20 s to notice, so an outpost can be left out while its tunnel still looks connected. Each
  opening therefore counts its resumes, and a server left out of a build is compared by that count as well
  as its generation. A server the session reached is compared by generation alone, so a resume never
  rebuilds a session that has everything. A household server that times out before the drop is noticed
  fails the session, as it does today.
- **An outpost whose dial fails while its tunnel stays connected, with no resume since, is still not tried
  again in that session.** ADR 0027 decided that, and it does not change.
- A server paused at the start of a turn is offline for that turn. Replacing the session is still safe,
  because a conversation's turns run one at a time.

### Channels during a pause

- **The connection's run continues**, with the same client. Its long poll, any pending approval and its
  other running calls wait.
- **A pause makes a health check inconclusive.** The check waits while the tunnel is paused. If the tunnel
  paused at any point during a check, that check decides nothing, even if the tunnel has already resumed.
  It runs again after the resume. A check that fails on a tunnel that stayed connected reconnects as today.
- **Continuing waits; starting does not.** `request_approval`, settling and receiving wait for the tunnel.
  `create_conversation`, `offer_approval` and `offer_alert` act as if the channel were not connected, each
  answering what ADR 0011 or its own contract already says for that case. An approval is already settled
  off the turn, and each alert already has its own task, so a settle that waits delays neither.
- **A reply waits only where nobody else is waiting for it.** `ReplyDispatcher` awaits every target before the
  next update, so one paused target would stop the reply everywhere. A turn's only target waits for its
  tunnel. With several targets, the turn stops waiting for a paused one, **including a send already under
  way when the pause is noticed**. That target is skipped for the rest of the turn, because sending it later
  parts would leave a gap in the middle. Its stream's completion is still sent once the tunnel resumes,
  off the turn, so nothing there is left open. It is reported as a failed target is today. Until a silent
  drop is noticed (about 20 s), a send can still hold the turn, as it can today for longer.

### Timeouts inside a paused tunnel

Measured on Kestrel (.NET 11) with a throwaway probe:

| Stalled exchange | Default limits | Data-rate limits off |
|---|---|---|
| Half-sent request body | **aborted after 5.9 s** (`MinRequestBodyDataRate`) | still waiting at 28 s |
| 64 MiB response nobody reads | still waiting at 28 s | still waiting at 28 s |
| Running call, no bytes either way | still running at 25 s | still running at 25 s |

**Corrected by ticket 10.** The limit is on the *average*, 240 bytes a second after a 5 s grace. The probe's body had
sent very little. Measured over a full 60 s pause, at the server and through the gateway and the bridge route:

| Stalled exchange, 60 s | Default limits | Request limit off |
|---|---|---|
| Upload with 16 MB of its body sent | finishes | finishes |
| Upload with 100 bytes, or none, of its body sent | **ended** | finishes |
| 32 MB response, one write or 1 KB writes (the 1 KB writes also through the gateway) | finishes | finishes |

So what a pause endangers is the small request, with less than about 14 KB of its body sent.

- **`MinRequestBodyDataRate` is turned off for requests that cross a tunnel**: on the listeners of tunnelled
  servers, on `BackCallGateway`'s Kestrel, and per request on the agent's own bridge route, which receives
  what the gateway streams. A dialled server's listener and the agent's other routes keep the limit.
- Response limits stay as they are, because the probe did not show a problem. They were tested for 28 s and
  one large response. A test covers a full 60 s wait, and they change only if it fails.
- **Other limits are not raised.** The daemon's 120 s covers an ordinary operation. A revocation keeps its
  10 s bound. If it fails, the daemon seals itself, and **whatever it could not deliver is withdrawn**, so
  a killed command still commits nothing. Work past the bridge's gate before the drop still finishes and
  is logged, as today.
- A command's own timeout keeps running during a pause.
- Outside services, such as Lemonade, may time out a paused upload. That call then fails as it does today.

### One `tools/list` per session build

- `McpClientManager` keeps what each dial gave: the client, its server, its tools, whether it is a machine,
  and its offline and waiting facts. Discovery takes these records instead of a client list and a set, and
  uses their tools. The agent's tools and its mounts' operations then come from the same list.

### Mount descriptors in `server/discover`

- A server with mounts declares the extension **`com.herfluffness/filesystem`** as `{ "mounts": [ … ] }`.
  Each entry is the same object its `filesystem://` resource publishes. **`AddFileSystemResource<TBackend>`
  registers both from one description**, so the two cannot differ. No server writes one by hand.
- Each description is built once per backend and never again, because the SDK builds its options for every
  stateless request. Each set of options gets its own dictionary, because the SDK may change it.
  Every input is fixed for the life of the server: the sandbox already reads its occupied names once, and
  the conformance test fails if a server's answer changes between two reads.
- **The resources stay**, for older agents. An agent that gets the extension makes no `resources/list` or
  `resources/read` call **for mounts**. Skills still use resources, and the published operations are still
  limited to the ones in `tools/list`.
- **No extension, or one without a `mounts` array, means the resource path.** The second case logs a warning.
  One unreadable entry in a valid list is skipped and logged, as one unreadable resource is today.
- The extension is the server's own word, like the resource. An outpost's mounts go through the same parser
  and the same machine-address check. Nothing in it grants trust.
- Fields are only ever added. A change of meaning needs a new extension id.
- **No cache.** SDK 2.4.0's client does not act on `ttlMs`, and an outpost can restart with other settings.

## Testing Decisions

- The tests run the real relay, the real `TunnelledServer` and the agent's real client over a **link the test
  can cut**: a small TCP proxy between server and hub. It can abort both sides, stop passing bytes
  without closing (a silent drop), cut after a given number of bytes (so inside a message), and pass on a
  clean close that has no reason. Tunnel tests stay at the round trip, as `tunnel.md` says.
- A server tool that counts its runs and can be held open proves each call ran **exactly once**.
- **A seeded test cuts at random points** in both directions, with several streams, small and large bodies,
  closes and resets. It checks every stream's bytes, the order of keys and calls, and that no call ran twice.
  A failure prints its seed. It also checks that the whole thing ends, because the main risk is a deadlock.
- Every wait uses `Eventually` and every timer the injected clock (`ArmedClock`), except the one test of
  Kestrel's limits, which needs real time and belongs with the heavy collections.
- **Both mixed pairs are tested**: a new server with an old relay, and an old server with a new relay. Each
  behaves as today. One test leaves a protocol 1 stream unread for longer than the new 10 s + 10 s, and its
  tunnel stays open.
- Request counts are read at the server (JSON-RPC methods received), never inferred from the client.
- `FileSystemServerConformanceTests` checks that every server's extension and resources say the same.
- Tests that cover today's drop behaviour are changed on purpose, each with its reason. A test that closes
  with `EndpointUnavailable` and "gone" now causes a pause, so one that means a closed tunnel uses a known
  ending.
- The smoke tier runs only when the user asks (ticket 11).

## Rules to Update

Each ticket updates the contract it changes: `tunnel.md` (wire, opening, pausing, registry, timings),
`own-servers.md` (offline servers, calls during a drop, channels), `outpost.md`, `channels.md`,
`sandbox.md`, `virtual-filesystem.md` and `mcp-hosting.md` (Kestrel limits). `CONTEXT.md` gains the paused
state. **No ADR**, unless the user asks for one.

## Out of Scope

- **Background jobs.** An agent restart, a long outage or a server restart still loses the running call. Jobs
  would need a spec of their own, with ids the agent saves before starting, ownership, leases, a kill command
  and a follow-up turn, over ordinary signed tool calls.
- MCP Tasks, Events and custom `subscriptions/listen` streams. Call tokens cover only `tools/call`, and
  both ends of that check must be extended before any of these is used.
- Saving an opening to disk, or resuming with another process or another agent replica.
- Deployment servers dialled at a URL. They have no tunnel.
- Retrying an outpost whose dial failed while its tunnel stayed connected (ADR 0027).
- A per-outpost wait, live command output, caching discovery results, and changing the file chunk format.
