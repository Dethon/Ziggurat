---
paths:
  - "Mcp.Hosting/Tunnel/**"
  - "Mcp.Hosting/ToolServerExtensions.cs"
  - "Infrastructure/Tunnels/Tunnel*.cs"
  - "Infrastructure/Tunnels/OpenTunnel.cs"
  - "Infrastructure/Tunnels/RelayHandler.cs"
  - "Infrastructure/Tunnels/CurrentTunnelStreams.cs"
  - "Infrastructure/Tunnels/RelayedOwnServers.cs"
  - "Infrastructure/Tunnels/BackCall*.cs"
  - "Infrastructure/Clients/Accounts/TunnelCredentialClient.cs"
  - "Infrastructure/Metrics/HttpMetricSink.cs"
  - "Agent/App/TunnelApi.cs"
  - "Agent/Modules/TunnelModule.cs"
  - "Domain/DTOs/Tunnel/TunnelProtocol.cs"
  - "Domain/DTOs/Tunnel/TunnelSettings.cs"
  - "Domain/DTOs/Tunnel/TunnelCredentials.cs"
  - "Domain/DTOs/Tunnel/BackCallProtocol.cs"
  - "Domain/DTOs/Tunnel/HouseholdServerNames.cs"
  - "Domain/tunnel.json"
  - "DockerCompose/docker-compose.yml"
  - "DockerCompose/.env"
  - "DockerCompose/caddy/Caddyfile"
  - "Tests/Integration/Tunnels/**"
---

# The tunnel

See also: `own-servers.md` (turns, offline, channels, key commands), `tunnel-forwarding.md` (browse pages, relayed calls), `tenant-kit.md`.

A household's **own server** (CONTEXT.md, "Households") is never dialled. It opens one outbound
WebSocket — its **tunnel** — to the **relay** in the agent, through the proxy's one route for it
(`/tunnel`), and everything the agent says to it travels inside. Spec:
`.scratch/tenants-tunnel/spec.md`.

## The wire

`Mcp.Hosting/Tunnel/TunnelMux.cs` is the whole protocol, used at both ends: **a stream multiplexer
over one WebSocket, and nothing more** (it knows nothing of MCP, pages or upgrades).

- **Binary messages** are stream frames (`Open`, `Data`, `Close`, `Reset`; layout and size limits in
  `TunnelMux`'s header and constants).
- **Text messages** are control messages (`TunnelControl`, `TunnelProtocol.cs`): `admitted` and `keys`,
  relay to server, delivered **in order among the frames**, so a key arrives before the call signed with it.
- **Either end opens streams**: relay odd, server even. Server-opened streams are **back-calls**,
  reset before admission.
- **A close from either end ends a stream in both directions**; a reset or the tunnel's end makes the
  next read throw `IOException`.
- **Two protocols, agreed before there is a stream.** The server offers the newest it speaks
  (`X-Ziggurat-Tunnel-Protocol`), and a relay that takes protocol 2 says so by putting `resume` in
  `TunnelAdmitted`, which is left out otherwise. With an older peer, or an end held to `Protocol: 1`
  (`TunnelSettings`, the way to turn protocol 2 off), everything after the offer is what it always was.
  The server reads `admitted` on the `TunnelSocket` itself, before it has a mux. The relay's mux sends it
  ahead of anything queued. **A connection that drops before the server has read it cannot be carried on**:
  the server has no resume id and has handled nothing, and the tunnel it opens replaces that one.
- **Protocol 2: each stream has a window** (`TunnelStream.Window`, 2 MiB each way), and reading credits
  the other end (`Credit`), so a stream nobody reads holds up only itself. **The reader never waits** —
  for a stream's reader, another stream or a send: what it has to say is posted to the one writer
  (`TunnelCarrier`). An end whose reader can wait stops hearing the acks and credits the other is waiting
  on. A callback the mux makes from the reader must not wait either (`accept` runs off it).
- **Every message is counted and kept until it is acknowledged** (`TunnelCarrier`), from the first after
  `admitted`; an ack is a running total and is not counted. `Open` and `Data` wait while 4 MiB is kept, or
  while more than a little is queued for the socket (so a short call is never behind megabytes of a file);
  closes, resets, credits and keys never wait, and past 8 MiB the tunnel closes. Nothing kept is merged,
  replaced or dropped: one not yet acknowledged may already have arrived. Every message also costs a
  fixed overhead, so tiny ones are bounded too.
- **A pause withdraws what an opener wrote on a stream that it has ended**, before the drop or during it
  (`TunnelMux.WithdrawEnded`, protocol 2): its kept `Data` is emptied, never removed, so the counts agree. The
  opener is the client of what the stream carries, and a client that hung up must not have its request
  done a minute later. **The other end's `Data` is never withdrawn**: it may close right after its whole
  answer. **Over a tunnel that stays connected nothing is withdrawn**: what was written arrives, however
  soon its stream was ended (a page's last WebSocket message).
- **A client on the server's machine is known to have hung up before the last of what it wrote is sent**
  (`ReadAhead`, every back-call). Its bytes otherwise wait in its connection's own buffers (megabytes), with
  its end hidden behind them, and what it left would complete its request after a pause. The last chunk
  in hand goes only when nothing on the connection is unread (`ReadAheadTests`, `TunnelWithdrawnTests`).
- A peer that does what the protocol never does (past a window, a credit or ack that cannot be) has its
  tunnel closed `ProtocolViolation`; a credit for a stream that has just ended is ordinary.
- **Protocol 1**: what arrives waits until it is read, up to 64 frames per stream, then the reader stops
  for the whole tunnel. Nothing is kept once it is written.

Tested at the round trip (`TunnelRelayTests`; streams beside each other, `TunnelFlowTests`; drops,
`TunnelResumeTests` over a `CuttableLink`; everything at once under random cuts, `TunnelRandomCutsTests`,
`TUNNEL_SEEDS=1-100` for more), never frame by frame, except what an end says to a peer that is not this
code: an older one, one that breaks the protocol, or one that resumes as only a test can
(`TunnelWireTests`). **A change to the mux, carrier or stream is run over many seeds, with the cores busy too.**

## A tunnel outlives its connection

A protocol 2 tunnel whose connection drops is **paused**: each end keeps its streams and what it sent, and
waits `ResumeWait` (60 s, the relay's, told to the server in `TunnelAdmitted.Resume`) **from when it
notices**. The server connects again and the tunnel goes on: **the same `OpenTunnel`, generation, streams
and calls**, so nothing inside sees more than a wait, and no call is ever made twice.

- **Carrying it on.** The server connects with its credential as always and `X-Ziggurat-Tunnel-Resume: 1`,
  and its first message is `resume(id, received, attempt)` — **never headers**, which a proxy may log. The
  relay verifies the credential as on every open, only then waits for that message (10 s), and finds the
  opening by its id (fixed time), which must be one that very credential was admitted on
  (`OpenTunnel.WasAdmittedOn`). It answers `resumed(received)`, and each end sends what the other has not
  had. None to carry on, or a count that cannot be: the same connection is admitted as a **new** opening,
  and the server ends every stream of the old one before it reads anything (`TunnelClient.CarryAsync`).
- **The old connection's reader has stopped before anything is counted** (`TunnelMux.ResumeAsync`): the
  relay may not know its connection is dead, and a message handled after the count was taken would be
  sent again and handled twice. A connection's writer is ended with its reader for the same reason.
- **Only a count the other end gives lets go of anything**, so a resume whose answer was lost is asked
  again. An attempt that a later one overtook is closed `NotResumed` and changes nothing.
- **Only a reason an end gives on purpose closes a tunnel** (`TunnelProtocol.Ends`), never a close's
  status: a proxy may send a clean close with the status `Restarting` uses. Anything else pauses it. An end
  that closes one itself (`TunnelMux.CloseAsync`) is never carried on, and a paused one closes at once.
- **A tunnel is not its connection's.** In the relay, `KeepAsync` holds each `OpenTunnel` until it closes,
  whatever request carried it; at the server, `TunnelClient` holds its `Opening`.
- **While it is paused the server tries from `ReconnectAfter` up to `ResumeRetryAtMost`** (5 s), each
  attempt given 15 s from dialling to the relay's answer, since a dial on a network that has gone can
  take minutes to fail. The backoff is held there too, and once the wait is over it goes on doubling from
  there up to `ReconnectAtMost`, so a network back just after the wait is found in seconds. `Unverified` is no ending: the tunnel waits and
  the server goes on trying.
- **A paused tunnel is over in one step** (`TunnelMux.OverNow`): between saying that it is ending and its
  being over, it could be carried on.
- **What is going through a paused tunnel waits; nothing new starts on one.** `Closed`,
  `McpServerEndpoint.Offline`, streams, pooled connections, `OpenStreamAsync`, `RelayHandler` and back-calls
  see an open tunnel, and so do revocation and suspension (`Open`). `Find`, `FindHome`, `StreamsTo`,
  `IOutposts.Live` and `TunnelListing` ask `IsConnected`: not there. One whose first connection has not begun
  counts as connected, since it is registered first. The agent's side waits on `ITunnelOpening`, which
  `OpenTunnel` is (`own-servers.md`, "A paused server"; `TunnelPausedTests`).
- **What a stopped call leaves running.** Its server hears of the stop once the tunnel is carried on, and
  ends it then, with its whole process tree. Otherwise it ends when the server's own wait does: on an
  outpost up to 50 s to notice a silent drop, plus the 60 s. A command's own timeout goes on running
  throughout, and its answer arrives once the tunnel is carried on.
- **A request may stall for as long as its tunnel is paused.** Kestrel ends one that averages under 240 bytes
  a second after its first five seconds, so after a pause it is the **small** request it ends, one whose head
  had arrived and whose body had hardly begun (under about 14 KB for a minute), never the large one. That
  limit (`MinRequestBodyDataRate`) is off wherever a request crosses a tunnel: on every listener of a
  tunnelled server (`AddTunnel`, once, so no server sets it), on the gateway, and on the agent's bridge
  route for a request whose call token is good, before any of its body is read. A dialled server and the
  agent's other routes keep it. A stalled request ends with its tunnel or its caller. **The limit on
  responses is left alone**: a full minute's pause ends none, in one write or in many small ones
  (`TunnelTransferTests`).
- **The resume id is a secret** (256 random bits, in both processes' memory alone): never a header, URL,
  log at any level, metric or error. A resume must say all of its fields (`JsonRequired`); one that does
  not read is closed `NotResumed`, with no tunnel touched.
- **The relay pings a protocol 2 tunnel by `ResumableKeepAlive` + `ResumableKeepAliveTimeout`** (10 s +
  10 s), known from the offer before it accepts the socket; the server, and any protocol 1 tunnel, keep
  `KeepAlive` + `KeepAliveTimeout` (20 s + 20 s). **Noticing takes longer than the sum**: .NET looks at a
  WebSocket's pings only every quarter of the shorter setting, and each of the two can be one look late, so a
  silent drop takes the relay up to 25 s and the server up to 50 s. The least time a server is left is when the
  relay knows at once: its first try comes at 51 s at worst, 9 s before the relay's wait is over
  (`TunnelOneSidedDropTests`, real time). Changing either pair or the wait is checked there.
  `TunnelPolicyFileTests` holds how these fit the wait and the
  sandbox daemon's own 120 s.

### A stream is a TCP connection to one of the server's own listeners

`TunnelClient` turns every relay-opened stream into a TCP connection to `127.0.0.1:<port>` of the
listener its tag names, so **no gate is rewritten and no request is handed to an in-process handler**:
`McpSecretGate`, `CallTokenGate` and `PagesListener` see a request exactly as if dialled. The `mcp` tag
(`TunnelProtocol.McpTag`) is the first bound address unless registered otherwise; a second listener is
named with `services.AddTunnelListener(tag, port)`.

## Opening a tunnel

The server connects to `Mcp:Tunnel:Hub` (`wss://<main host>/tunnel`) with `Authorization: Bearer
<tunnel credential>` and `X-Ziggurat-Tunnel-Server: <name>` on the upgrade — **never in the URL**,
which the proxy logs. The relay (`TunnelRelay`):

- **Asks the accounts service on every open** (`TunnelCredentialClient`, `POST
  /accounts/internal/tunnels/verify`, as `CALLERS__agent`; contract in tunnel-credentials.md). Only a 404
  is a refusal; any other failure is the service's, never reported as the credential's.
- **Refused** (`Unknown`, `Revoked`, `AnotherServer`, `Suspended`): closed `PolicyViolation` with the
  reason, published as `ErrorEvent` (`ErrorType` `TunnelRefused`) — **never the credential**; a known
  credential's refusal is filed under its household (`TunnelCredentialRefused.TenantId`).
- **Unverified** (accounts did not answer): closed `InternalServerError`, `Unverified`; not a refusal.
- **Admitted**: sent `TunnelAdmitted(TenantId, ServerName, Audience, Keys)` — household and name from
  the **verified credential**, never the claim; audience `ServerAddress.Tunnelled(household, name).Name`.

**Whatever ends a credential while its server is being admitted is heard.** A revocation or suspension is
announced once, to close what is open then, and a server whose credential was verified just before has
nothing open yet. So each connection begins a `TunnelRegistry.BeginAdmission` **before** accounts is asked,
every announcement is kept for the admissions under way, and `Add` asks the admission in the step that
registers the tunnel (`TunnelResumeTrustTests`). A server carrying a tunnel on may take 10 s to say which,
so this matters most there: its tunnel has been closed by then, and nothing opens in its place. **A
tunnel is registered before its server is sent `admitted`** (the mux's first message): a server whose
connection drops straight after may ask for it at once, and one registered late would replace whatever
it was given instead. **A
credential refused as `Revoked`, `Suspended` or `Unknown` also closes the tunnels that very credential
opened** (`RefusedAsync`, fixed time), paused or not: an announcement may never have arrived.
`AnotherServer` closes nothing.

How a tunnel ends (the close description, which is the reason `TunnelProtocol.Ends` knows): a refusal's reason; `Replaced` (a newer
opening of the same server); `Revoked` and `Suspended` (`TunnelRevocationListener` on
`accounts:tunnel-credentials:revoked` and `accounts:households:suspended` — a suspension closes every
tunnel of the household, outposts included, paused ones at once — the tunnel removed from the registry
before its close is sent; a suspended household's servers return by themselves once resumed);
`Restarting` (agent stopping, closed `EndpointUnavailable` so shutdown is not held open; a paused tunnel
closes at once). The server's one reason is `Stopping`, sent as its host **begins** to stop
(`ApplicationStopping`) and given 2 s: its listeners stop before its hosted services and wait for running
calls, which only the tunnel's end ends. Its streams are never ended ahead of that, or a call would fail
as a broken connection instead of a server gone offline. A server that crashed says nothing, so its calls
wait out the pause unless it comes back, which replaces its tunnel at once. Refusals, `Replaced`, `Revoked` and `Suspended`
all close with `PolicyViolation` (`TunnelRelay`, `TunnelRevocationListener`), which `TunnelClient` reads as
"wait the longest"; `Unverified` and `Restarting` do not, so those servers come back on the ordinary backoff.

## The server's end

`AddMcpHost` reads `McpGateSettings.Tunnel` (`TunnelSettings`): a server given all three of
`MCP__TUNNEL__HUB`, `MCP__TUNNEL__CREDENTIAL`, `MCP__TUNNEL__SERVERNAME` is tunnelled, otherwise dialled.
**No server writes tunnel code.** Tunnelled, the host:

- runs `TunnelClient`, carrying a dropped tunnel on where it can and otherwise reopening with backoff
  (`ReconnectAfter` doubling to `ReconnectAtMost`, reset once admitted); a `PolicyViolation` close waits the most, so two servers claiming one name do not flap.
- gates `/mcp` behind **the tunnel credential** instead of `Mcp:SharedSecret`, which the relay presents
  on every forwarded request (`RelayHandler`), so **no deployment holds a household server's secret** —
  the deployment's compose and `.env` gain nothing; the kit's `.env` holds one credential per server.
- checks call tokens against `TunnelTrust`: audience and keys handed over **this tunnel**, never
  `Mcp:Audience` or `Mcp:AgentKeysUrl`; none before admission (`KeysUnavailable`), and each `keys` message
  **replaces** the set (`TunnelTrust`), so the relay always sends the whole published set — which is how
  retirement reaches the server.

**The hub's certificate** is checked as any HTTPS client does. `MCP__TUNNEL__HUBCERTIFICATEAUTHORITY`
(a PEM root, read once at start) additionally trusts a chain to that root
(`X509ChainTrustMode.CustomRootTrust`); the hub's intermediates go into the build (`ExtraStore`), never
trusted by themselves; a name mismatch or no certificate is refused either way. Tested in
`TunnelRelayTests` and on the smoke stack.

The timings (pings, reconnecting, the wait to be carried on) are one shared policy file,
`Domain/tunnel.json` (`mcp.tunnel`), whose values are also the type's, for an outpost installed without
it, read by `BindSettings` and the agent's `GetSettings` before the
environment (`TunnelPolicyFileTests`).

## Keys

The relay sends the agent's published keys in `TunnelAdmitted`, then **before any exchange it
forwards, whenever `SigningKeyStore.PublishedKeys` differs from what it last sent** (`RelayHandler` →
`OpenTunnel.SendKeysIfChanged`) — per exchange, not per pooled connection — so the server holds
them before reading the call; retirement goes the same way. No public route serves the agent's keys
to a household.

## The registry: one opening is one generation

`TunnelRegistry` holds open tunnels, **at most one per (household, server name)**. Each `OpenTunnel`
is one connection generation (ADR 0012): `Generation` process-wide and increasing, `Closed` a token,
`Client` an `HttpClient` whose every connection is a stream to the `mcp` listener, failing
`HttpRequestException("<name> went offline: its tunnel closed")` once gone.

- `Find(tenantId, serverName)`: a connected tunnel or none (one paused or closing is none, so no caller
  checks again). `Open`: a snapshot, paused ones included.
- `WatchAsync(ct)`: every open tunnel as `TunnelOpened`, then each `TunnelOpened` /
  `TunnelClosed(tunnel, reason)`, nothing missed between; a replacement publishes the old
  `TunnelClosed(Replaced)` before the new `TunnelOpened`.
- `StreamsTo(tenantId, serverName, tag)`: an `HttpMessageHandler` for the agent's **own** requests to a
  household server's listener (the Lemonade forwarder's `chat`), presenting nothing. Every request asks
  `Find` first and drops a stale pool (`CurrentTunnelStreams`), so a revoked tunnel still carrying bytes
  is never ridden and another household's same-named server never is; none connected fails `"<name> is
  offline: its tunnel is not open"`. Tested in `TunnelStreamsTests`.
- A server that opens a new tunnel **replaces** its old one (closed `Replaced`), paused or not. Nothing
  carries over between generations. One that carries its tunnel on has the same generation, and
  `WatchAsync` says nothing of the pause. ADR 0012 holds as written: its reason for a generation is that a
  reconnect can reach another process, and the resume id is in both processes' memory alone.

## Back-calls

What a household's server still needs of the deployment it asks for over its own tunnel, and only
that: a stream it opens with one of `BackCallProtocol`'s tags, carrying HTTP/1.1.

| Tag | From (server name) | Reaches | Paths (all POST) | For |
|---|---|---|---|---|
| `accounts` | `voice` | the accounts service (`Accounts:BaseUrl`) | `/accounts/internal/resolve`, `/accounts/internal/guest` | voice's speakers and guest |
| `accounts` | `websearch` | the accounts service | `/accounts/internal/household-config/brave-search` | the household's Brave key; neither server reaches the other's paths (`BackCallTargets`' grants) |
| `topics` | `voice` only | the agent's own `TopicMinting.Path` | `/internal/topics` | voice's topics |
| `lemonade` | `voice` only | the shared Lemonade (`backCalls:lemonadeUrl`) | `/v1/audio/transcriptions`, `/v1/audio/speech` | voice's STT and TTS |
| `vfs-bridge` | `sandbox` only | the agent's own exec bridge | under `/api/vfs-bridge/` | the sandbox's FUSE daemon |
| `metrics` | any but an outpost | the relay itself | `BackCallProtocol.MetricsPath` (`/events`) | any server's metric events; the sandbox's own heartbeat alone (`BackCallTargets.MayPublish`: its container runs the model's commands, which can dial the port) |

**A back-call is for the servers that make it**, by the verified credential's server name
(`HouseholdServerNames.Voice`/`.Sandbox`; an outpost is `outpost-<NAME>` and publishes no metrics).
The accounts back-call mints a voice assertion for anyone in the household, and topics are minted on
such assertions, so a printer, vault, library or outpost must not reach them; nor voice the bridge. A
new back-call, or a server that comes to need one, names its server here and in `BackCallTargets`.

- **The server's end is a loopback port per back-call** (`MCP__TUNNEL__BACKCALLS__<tag>=<port>`,
  `TunnelSettings.BackCalls`, served by `BackCallForwarders`; with no tunnel admitted a connection is
  closed at once). A client changes only its address — `ACCOUNTS__BASEURL`, `AGENT__BASEURL`,
  `STT__OPENAI__BASEURL`/`TTS__OPENAI__BASEURL`, `METRICS__URL` (`http://127.0.0.1:<port>/events`), the
  sandbox's `VFSBRIDGEURL` (`http://127.0.0.1:<port>/api/vfs-bridge`). A server names only the
  back-calls it makes: anything beside it, a sandbox command included, can dial those ports and reaches the allowlist and no more. Accepted
  connections are `NoDelay` (`ABackCallRequest_IsNotHeldBackByTheRelaysSocket`).
- **The relay's end is a Kestrel of its own** (`BackCallGateway` over `BackCallTransport`: one stream,
  one connection), so Kestrel reads the HTTP, never a parser of ours; the tunnel rides as the
  `BackCallOrigin` feature. Not the agent's Kestrel: a listener added in code replaces its configured
  ones. A connection's dispose never throws (its stream reset under it refuses the last flush): Kestrel
  keeps tracking one that did, and the agent's stop waited out its whole timeout
  (`AChangeBeingMadeWhenTheTunnelDrops_IsFinishedAndLogged`). Another tag is reset and reported (the mux reads only `MaxTag` bytes of one, since a refusal quotes it); a non-POST, a path off its tag's list (a `..` in a bridge path included),
  or a server the tag is not for is 403, reported as `ErrorEvent` `BackCallRefused` — never the
  credential.
- **Every back-call it lets through says who asked**: `X-Ziggurat-Back-Call-Household` and
  `X-Ziggurat-Back-Call-Server` from the verified credential, after removing every header the server
  sent under that prefix. Bodies stream both ways; Kestrel's body limit is off because each target
  bounds its own.
- **Each target believes what it already believed.** The bridge trusts only its call token, passed through in `Authorization`; topic
  minting only the accounts assertion. **The accounts back-call is shown the tunnel's own credential**:
  the relay replaces `Authorization` with it and the accounts service checks that live credential itself
  (`InternalCallers.HouseholdServer` for `voice`, `HouseholdWebSearch` for `websearch`, channel-identity.md; any other server 403) rather than trusting
  the relay's allowlist alone — so tunnelled voice holds no deployment secret, no header is believed
  by a service every compose container can reach, and the household is the credential's. The relay's own `CALLERS__agent` is never lent out.
- **Metrics are published by the relay.** A server given `METRICS__URL` posts each event
  (`HttpMetricSink`) instead of publishing to Redis (so voice opens no Redis connection): one `MetricEvent` per POST,
  ≤ 64 KiB, else 400. The relay publishes it with `Origin` = the
  server's synthetic address and `TenantId` = the tunnel's household, over whatever the server said
  (`.claude/rules/observability.md`, "Households").
- **Tested at the round trip** (`BackCallGatewayTests`; `SandboxOverTunnelE2ETests` for the bridge).

## Outposts are tunnels too

An outpost (`.claude/rules/outpost.md`, which owns `TunnelledOutposts`) is a server whose credential
was minted for `outpost-<NAME>` (`Domain/Outposts/OutpostServerName.cs`): the prefix on the
**verified** name tells it apart, never anything on the open, and keeps an outpost from replacing an
own server of the same NAME. A consumer of `Open` or `WatchAsync` tells a machine apart with
`OutpostServerName.NameOf`: a channel follows its tunnel by its own server name, so never takes a machine for a channel; `TunnelListing`
deliberately shows a machine as `outpost-<NAME>`.
