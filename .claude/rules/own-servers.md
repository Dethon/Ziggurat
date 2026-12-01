---
paths:
  - "Infrastructure/Agents/IOwnServers.cs"
  - "Infrastructure/Agents/IOwnChannelServers.cs"
  - "Infrastructure/Agents/OwnServerEndpoints.cs"
  - "Infrastructure/Agents/McpServerEndpoint.cs"
  - "Infrastructure/Agents/ITunnelOpening.cs"
  - "Infrastructure/Agents/SessionReach.cs"
  - "Infrastructure/Agents/Mcp/McpClientManager.cs"
  - "Infrastructure/Agents/Mcp/ServerLink.cs"
  - "Infrastructure/Agents/McpAgent.cs"
  - "Infrastructure/Agents/Mcp/QualifiedMcpTool.cs"
  - "Infrastructure/Tunnels/RelayedOwnServers.cs"
  - "Infrastructure/Tunnels/TunnelListing.cs"
  - "Agent/App/ChannelConnectionHost.cs"
  - "Agent/App/TunnelApi.cs"
  - "Agent/Commands/AgentCommand.cs"
  - "Domain/DTOs/Tunnel/ConnectedServers.cs"
  - "Domain/DTOs/Tunnel/TunnelCredentials.cs"
  - "Tests/InProcessOwnServers.cs"
  - "Tests/Integration/Tunnels/HouseholdChannelServersTests.cs"
  - "Tests/Integration/Tunnels/TunnelledChannelTests.cs"
  - "Tests/Integration/Tunnels/TunnelledAgent.cs"
  - "Tests/Integration/Tunnels/TunnelledHomeAssistant.cs"
  - "Tests/Integration/Tunnels/RedelegationOverTunnelTests.cs"
  - "Domain/Agents/ChatThreadResolver.cs"
---

# A household's own servers in the agent

See also: `tunnel.md` (wire, opening, registry, back-calls), `tunnel-forwarding.md`, `tenant-kit.md`.

## Reaching a household's server from a turn

- **An agent definition names a household's server by its name** — a bare DNS label (`TunnelCredentialProtocol.IsServerName`) — beside shared servers' URLs: `["vault", "http://mcp-scheduling:8080/mcp"]`. `AddAgent` refuses an endpoint that is neither, and `ServerAddress.FromUrl` refuses anything not http(s) with a host, so the two never confuse. The projection makes a name `McpServerEndpoint.OwnServer(name)` (`NamesOwnServer`), carrying **no credential** (the relay presents the tunnel's, `RelayHandler`).
- Every reader of a configured endpoint (projection, channel host, key commands) goes through `McpServerEndpoint.Of(address, credential)`, and every dial through `McpClientManager.TransportFor` (`McpEndpointTransport` outside Infrastructure): **nothing else tests `IsServerName` on an endpoint or presents a credential by hand.**
- The household travels as data: `ConversationGroup` passes the verified identity's tenant (a person's or **the guest's**) to `IAgentFactory.Create(..., tenantId)` → `AgentSpec.TenantId`; a worker takes its parent's via `SpawnContext.TenantId`.
- **Resolved at every turn's start** (`OwnServerEndpoints`, beside the outposts in `SessionReach.ResolveAsync`, which `McpAgent` reconciles each turn over), in definition order (mounts claim their names in that order), through **`IOwnServers`**: the deployment's `RelayedOwnServers` (the open tunnel's endpoint, bound to that generation); in-process stacks register their own — `EvalStack.OwnServers` (a name stands for compose server `mcp-<name>`), `Tests/InProcessOwnServers.cs` — and **no tunnel runs in either**.
- A registered agent may name a household server too: the name reaches only the turn's own household's server, and the call token still names the person.
- **A registry read outside any conversation** (`ViewerRegistries`, `.claude/rules/virtual-filesystem.md`) resolves the household's servers through the same `SessionReach`, offline and not-set-up alike, and **never its outposts**.

### The synthetic address

`ServerAddress.Tunnelled(household, name)`: `Name` = `<name>.<household>.tunnel` — the call token's audience, never resolved; `Qualifier` = the bare name, so tools are `mcp__vault__…` in every household and whitelists read the same; `CacheKey` = the full name, so the per-process prompt cache never serves one household's server prompts to another.

## Offline servers

**An exception to ADR 0027, for tunnel endpoints only** (the ADR itself is not edited; this is where the exception is recorded). A household server named in a definition is `Configured`, yet one not connected **does not fail the session**: it is left out of the turn and named in its context. Shared servers' URL endpoints keep ADR 0027: retried, then fatal.

- **Reconciled at each turn's start**: `OwnServerEndpoints.Resolve` answers an `OwnServerResolution` (endpoints to dial, names left out, one `ServerState(name, online, generation, withheld)` per named server). A server withheld by name (`.claude/rules/household-config.md`, "The agents a household runs") is neither dialled nor on the offline line, yet keeps a state, so a turn after the household sets it up builds a new session that reaches it (`SessionReach` asks each turn).
  - `McpAgent` compares the states with the next turn's (`ServerReach.ReachesTheSameAs`): equal reuses the session; any difference — online, offline, or **a new tunnel generation** — disposes it and builds a new one. Replacing it mid-conversation is safe only because a conversation group's turns run one at a time (`ConversationGroup`), so the replaced session has no call in flight. Outposts compare the same way (`ComposedEndpoints.ReachesTheSameMachinesAs`) when `usesOutposts` (a worker's ANDed with its parent's, ADR 0028).
  - A new generation's tools enter only at a turn's start, never under a running turn (ADR 0012). In-process stacks have no generations (`InProcessOwnServers` answers null): presence alone is the key.
- **Unreachable** is no connected tunnel of that name for the household (a paused one is not), or a turn naming no household (the relay, `RelayedOwnServers`, answers null for both). A server whose tunnel drops or closes after its lookup is left out of the session ("A paused server"), and it is dialled once, never retried; failing any other way still fails the session.
- **The context line** is stamped on the turn's own user message as data (`SetOfflineServers`), **never in the system prompt**, so the cached prefix is untouched; `TurnDecoration.OfflineLine` renders it first: `[Offline household servers: printer, vault. Their tools are missing this turn; tell the user if the request needs them]`. It persists with the message so history decorates the same bytes; a turn with nothing offline clears it.
- **A lost call says only what is known, and one class says it** (`ServerLink`, which every model tool, `QualifiedMcpTool`, and every mount, `McpFileSystemBackend`, calls through; `transient_dependency` throughout). **In flight when its tunnel closes** (on the endpoint's `Offline`), its outcome is **unknown**, whatever the transport threw — never "not done", which invites a second run; a mount operation that can change something (`FileSystemOperation.Changes`) says to check before doing it again. A mount on a dialled server has no tunnel to ask: a connection that was never made (`HttpRequestError.ConnectionError` and its like) was not sent, anything else is unknown (`DialledMountAwayTests`). A later call in the same turn is not sent: "is offline … nothing was done", or, when a newer tunnel opened since (`McpServerEndpoint.Reconnected`, `TunnelRegistry.ReopenedSince`), "reconnected after this turn began … not sent", hinting that asking again works. **Every hint says the model cannot retry by itself after its reply** (user's decision, pass 19: the model promised retries it could not make).

### A paused server

A tunnel whose connection dropped may be carried on (`tunnel.md`, "A tunnel outlives its connection"): the same opening and generation, so nothing compared by generation notices. `TunnelPausedTests`.

- **A call waits before anything of it is sent** (`ServerLink`, on `ITunnelOpening.ConnectedAsync`), so for tools, mounts and a sandbox command's calls alike, a turn stopped or a tunnel closed while it waits means nothing was sent. One already sent when the connection drops waits inside the tunnel, and its outcome is unknown if the tunnel closes.
- **A turn that starts during a pause goes without the server**, named offline, and waits for nothing.
- **A session build never waits out a pause.** `McpClientManager.ReachAsync` asks one server everything a build asks (dial, tools, prompts, skills, mounts) and gives it up as soon as its tunnel is known to have dropped or closed. **It is left out whole**: never tools without mounts. Nothing asked of a server belongs outside it (`DialledServer.Mounts` is read there and mounted later, with no further request). Until the relay notices a silent drop (20 s at most), only the dial has a bound of its own, 10 s.
- **A session is compared by what it reached, not by what was looked up** (`SessionReach.BuildAsync` answers both the session and its `ServerReach`; keep that one). A server left out because its tunnel dropped counts as offline (`ServerReach.Less`), so the turn that finds it connected builds a new session, though the generation is the same. An outpost that was connected and did not answer still counts as there and is not asked again in that session (ADR 0027) until its tunnel has been carried on (`McpServerEndpoint.Resumes`): a drop nobody has noticed looks just like that. Anything reached is compared by generation alone, so a resume never rebuilds a complete session. `ReachesTheSameAs` is asked **of the session's reach**, about what is found now.

### Listing a household's connected servers

`docker exec agent dotnet Agent.dll list-household-servers --household <tenantId>` prints each connected tunnel and the tools it lists through it now (`TunnelListing`), plus its credential id (`ConnectedServer.CredentialId`), which the owners' servers page marks in use (`.claude/rules/admin-owner-pages.md`, "Own servers"). The registry lives in the serving process alone, so the command asks `GET /internal/tunnels/{tenantId}` (`ConnectedServers.Path`; `/internal` is never routed by the proxy) behind `AGENTAPI__SHAREDSECRET`.

**The key commands reach every household's servers the same way.** `redelegate` and `retire-signing-keys` ask every channel endpoint for its delegations (`.claude/rules/delegations.md`); one named by server name is every household's server of that name, each only inside its own tunnel (`CommandServers`).

- `CommandServers` asks the agent `GET /internal/tunnels/servers/{name}` (`ConnectedServers.Holders`), which asks the accounts service who holds one (`TunnelCredentialProtocol.HoldersPath`; shape in tunnel-credentials.md) and answers each as a `HouseholdServer`. The source is the credential, **not the registry**: a server whose tunnel is closed still keeps its delegations, and only its credential says it exists.
- Each connected one is dialled at `/internal/tunnels/{tenantId}/{name}/mcp` (`ConnectedServers.Mcp`, `McpServerEndpoint.ThroughAgent`: agent API secret, calls signed for that household's synthetic address); `TunnelForwarder.ForwardAsync` sends it down that household's tunnel alone on the `mcp` tag, the pool presenting the tunnel credential and the command's `Authorization` withheld.
- Output names each by household — `homeassistant of household Casa (<id>): asked, 2 delegation(s) kept.` One not connected is **not asked**, saying why (tunnel not open, or household suspended); an agent or accounts service that cannot say who holds a server leaves that endpoint `could not be asked`. Either way **retiring keys refuses** unless every holder's kit servers are online, or `--force` (`RedelegationOverTunnelTests`).

## A household's channel server

A server that is also a channel (web search, library, Home Assistant, voice) is named in `channelEndpoints` **by its server name instead of a URL** — `{ "channelId": "homeassistant", "endpoint": "homeassistant" }`; `AddAgent` refuses a channel endpoint that is neither. Such an endpoint is **every household's server of that name**, each household's tunnel a connection of that household's (`ChannelHousehold.Own`, `.claude/rules/channels.md`): nothing is configured per household, so onboarding stays a credential and a kit. Which household a tunnel is, and whether it is the home, comes from the accounts service, not a setting (`TunnelCredentialVerified.Home` → `OpenTunnel.TenantId`, `OpenTunnel.Home`).

- `ChannelConnectionHost` runs a URL endpoint once, presenting `McpCredentials.For(url)`. A server-name endpoint it **follows**: `IOwnChannelServers.WatchAsync(name)` (deployment: `RelayedOwnServers` over `TunnelRegistry.WatchAsync`) yields each `OwnServerOpening`. A household's first opening makes its connection (`householdConnection`, which `InjectorModule` points at the live connection set), run once per opening; a newer opening of the same household's server finishes the old run before the new one starts (one connection holds one client); no household's opening touches another's run.
- **A pause ends no run**: the opening is the same, so the connection and whatever is going over it are too (`.claude/rules/channels.md`, "A channel whose tunnel is paused keeps its connection"). A dial waits out a pause before each attempt.
- **A run that returns lets go**: `McpChannelConnection.RunAsync` stops its pump and disposes its client when its token goes, so a channel whose tunnel closed (revoked, suspended, or dropped and not carried on in time) is **not connected** (ADR 0011) until the next opening, which starts from nothing (ADR 0012). The connection stays in the set; away, it never fails the agent (ADR 0027). Registration, health checks and `channel_receive` go over the tunnel's client, signed for the synthetic address.
- **A message is believed for its connection's household alone.** `ConversationGroup` refuses a message on a household's connection whose verified household is another — a person's or guest's assertion, a fire's delegation, or the household its server says it keeps the object under — before anything is built (`ChatMonitor.WrongHouseholdErrorType`, `WrongHousehold`, published under the connection's household naming both; a person's turn is answered as refused).
  - A turn acting for nobody through a household's server (a download notice, an undelegated watch), or a fire whose server names a household it keeps the object under, is **that household's** (`HouseholdChannels.HouseholdOfTurn`): its agent is built for, and delivers to, that household, never the home.
  - **A conversation is one household's** — the first naming turn's, else its topic's (`ChatThreadResolver.HouseholdOfAsync`): another household's message naming it is refused as `WrongHousehold` before it joins the group or its history is read.
  - Refused assertions and delegations on a household's own server are counted under that household. Otherwise a fire is checked as every fire is (`.claude/rules/delegations.md`, "Deferred turns"), and a reply goes through whichever opening is current.
- A stack hosting servers in process names channels by URL; nothing follows a tunnel, so `InProcessOwnServers` needs no `IOwnChannelServers`.

Tested at the round trip in `TunnelledChannelTests` and `HouseholdChannelServersTests` (over `TunnelledAgent`: the real relay, channel host and monitor), and in `ChannelConnectionHostTests` (one run per opening, never two at once).
