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

A household's own server is never dialled; it opens one outbound WebSocket to the agent's relay. Spec: `.scratch/tenants-tunnel/spec.md`.

## The wire

- **`TunnelMux` is a stream multiplexer and nothing more** (no MCP, pages or upgrades). Control messages stay in order among the frames, so a key arrives before the call signed with it.
- **The reader never waits** (nor its callbacks); it posts to the one writer (`TunnelCarrier`). A reader that waits stops hearing the acks and credits the other end waits on.
- **Nothing kept is merged, replaced or dropped** until acknowledged: it may already have arrived.
- A pause withdraws only the **opener's** `Data` on a stream it ended (emptied, never removed): a client that hung up must not have its request done a minute later.
- **A change to the mux, carrier or stream is run over many seeds** (`TunnelRandomCutsTests`, `TUNNEL_SEEDS=1-100`) **with the cores busy too.**

## A tunnel outlives its connection

A protocol 2 tunnel whose connection drops is **paused** for `ResumeWait` (60 s); a resume keeps the same `OpenTunnel`, generation, streams and calls, so no call is made twice.

- **The resume id is a secret**: never a header, URL, log, metric or error. A resume re-verifies the credential and accepts only an opening that credential was admitted on (`OpenTunnel.WasAdmittedOn`, fixed time).
- **The old connection's reader stops before anything is counted** (`TunnelMux.ResumeAsync`), or a message handled after the count is handled twice.
- **Only a reason an end gives on purpose closes a tunnel** (`TunnelProtocol.Ends`), never a close status: a proxy may send a clean close with `Restarting`'s status.
- **Paused: in-flight work waits, nothing new starts** — lookups that start work ask `IsConnected`.
- **`MinRequestBodyDataRate` is off wherever a request crosses a tunnel** (`AddTunnel`, the gateway, the agent's bridge route once the call token is good): after a pause Kestrel kills the *small* stalled request. The response limit stays.
- Timings: shared policy file `Domain/tunnel.json`, mirrored as the type's defaults. The server's first retry after a silent drop must land inside the relay's wait (`TunnelOneSidedDropTests`, `TunnelPolicyFileTests`).

## Opening a tunnel

- Credential and server name ride headers, **never the URL** (the proxy logs it).
- **Accounts is asked on every open and every resume.** Only a 404 is a refusal; any other failure is `Unverified`. Household and name come from the **verified credential**, never the claim; no refusal event carries the credential.
- **A revocation or suspension landing mid-admission is heard**: `BeginAdmission` precedes the accounts call; a tunnel is registered before `admitted` is sent (`TunnelResumeTrustTests`). A `Revoked`/`Suspended`/`Unknown` refusal also closes that credential's open tunnels.
- Policy closes use `PolicyViolation` ("wait the longest"), so two servers claiming one name don't flap. A stopping server sends `Stopping` before ending any stream, or a call fails as a broken connection instead of an offline server.
- **One tunnel per (household, server name)**; a new opening replaces the old, and nothing carries over between generations (ADR 0012).

## The server's end

- **No server writes tunnel code** (`AddMcpHost`). `/mcp` asks for the tunnel credential the relay presents: **no deployment holds a household server's secret**; its compose and `.env` gain nothing.
- Call tokens are checked against `TunnelTrust`, never `Mcp:Audience`/`Mcp:AgentKeysUrl`. Each `keys` message **replaces** the set, so the relay always sends the whole published set (that is how retirement arrives).
- A relay-opened stream becomes a TCP connection to the server's own loopback listener, so the gates see a request exactly as if dialled. Never hand a request to an in-process handler.

## Keys

Sent, if changed, **before each forwarded exchange**, not per pooled connection. No public route serves the agent's keys to a household.

## Back-calls

A household server reaches the deployment only over its tunnel, by a tag granted to its **verified** server name (`BackCallTargets`).

- **A back-call is for the servers that make it**: the accounts back-call mints voice assertions for anyone in the household, so no printer, vault, library or outpost may reach it; the sandbox publishes only its own heartbeat (its container runs the model's commands). A new back-call names its server in `BackCallTargets`.
- Each is a loopback port anything on the machine can dial: give a server only the back-calls it makes.
- The relay end is its own Kestrel, never the agent's (a listener added in code replaces the configured ones). **A connection's dispose never throws**: Kestrel kept tracking one that did, and the agent's stop waited out its whole timeout.
- **Who asked is stamped from the verified credential** (`X-Ziggurat-Back-Call-*`), after stripping whatever the server sent under that prefix.
- **Each target believes only what it already believed**: the bridge its call token, topics the assertion; accounts is shown the tunnel's own credential (the relay replaces `Authorization`) and checks it live. `CALLERS__agent` is never lent out.
- A relayed metric's `Origin` and `TenantId` are the tunnel's, over whatever the server said.

Consumers of `Open`/`WatchAsync` tell an outpost apart with `OutpostServerName.NameOf` (`outpost.md`).
