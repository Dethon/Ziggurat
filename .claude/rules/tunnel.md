---
paths:
  - "Mcp.Hosting/Tunnel/**"
  - "Infrastructure/Tunnels/**"
  - "Infrastructure/Clients/Accounts/TunnelCredentialClient.cs"
  - "Accounts/Tunnels/**"
  - "Accounts/Internal/TunnelVerification.cs"
  - "Agent/App/TunnelApi.cs"
  - "Agent/Modules/TunnelModule.cs"
  - "Domain/DTOs/Tunnel/**"
  - "Domain/tunnel.json"
  - "Tests/Integration/Tunnels/**"
---

# The tunnel

A household's own server is never dialled; it opens one outbound WebSocket to the agent's relay.

## The wire

- **`TunnelMux` is a stream multiplexer and nothing more.** Control messages stay in order among the frames, so a key arrives before the call signed with it.
- **The reader never waits**, nor its callbacks: it would stop hearing the acks and credits the other end waits on.
- **Nothing kept is merged, replaced or dropped** until acknowledged. A pause withdraws only the **opener's** `Data` on a stream it ended.
- **A change to the mux, carrier or stream is run over many seeds** (`TunnelRandomCutsTests`, `TUNNEL_SEEDS=1-100`) **with the cores busy too.**

## A tunnel outlives its connection

One whose connection drops is **paused** for `ResumeWait`; a resume keeps the same `OpenTunnel`, generation, streams and calls, so no call is made twice.

- **The resume id is a secret**: never a header, URL, log, metric or error. It proves which server, not that it is still allowed.
- **The old connection's reader stops before anything is counted**, or a message is handled twice.
- **Only a reason an end gives on purpose closes a tunnel** (`TunnelProtocol.Ends`), never a close status, which a proxy may send.
- **Paused: in-flight work waits, nothing new starts**: lookups that start work ask `IsConnected`.
- **`MinRequestBodyDataRate` is off wherever a request crosses a tunnel**: after a pause Kestrel kills the *small* stalled request.
- Timings: `Domain/tunnel.json`, mirrored as the type's defaults.

## Opening a tunnel

- Credential and server name ride headers, **never the URL** (the proxy logs it). Household and name come from the **verified credential**, never the claim.
- **Accounts is asked on every open and every resume**, which is what keeps a revoked credential out, not the Redis announcement. Only a 404 is a refusal; any other failure is an outage.
- `BeginAdmission` precedes the accounts call and a tunnel is registered before `admitted` is sent, or a revocation landing mid-admission goes unheard.
- **One tunnel per (household, server name)**; a new opening replaces the old, and nothing carries over between generations (ADR 0012).
- Credentials are kept as SHA-256 alone and **revoked, never deleted**; several live ones per server let rotation have no gap.

## The server's end

- **No server writes tunnel code** (`AddMcpHost`), and no deployment holds a household server's secret.
- Each `keys` message **replaces** the set, so the relay always sends the whole published set, before each forwarded exchange.
- A relay-opened stream becomes a TCP connection to the server's own loopback listener, so the gates see a request exactly as if dialled. Never hand a request to an in-process handler.

## Back-calls

A household server reaches the deployment only over its tunnel, by a tag granted to its **verified** server name (`BackCallTargets`).

- **Give a server only the back-calls it makes**: each is a loopback port anything on the machine can dial, the accounts one mints voice assertions for anyone in the household, and the sandbox runs the model's commands.
- **Who asked is stamped from the verified credential** (`X-Ziggurat-Back-Call-*`), after stripping what the server sent under that prefix; a relayed metric's `Origin` and `TenantId` likewise.
- `CALLERS__agent` is never lent out. **A connection's dispose never throws**: Kestrel kept tracking one that did, and the agent's stop waited out its whole timeout.

Tests: pub/sub ignores the leased database, so a test reads only revocations naming its own credential.
