---
paths:
  - "Infrastructure/Agents/IOwn*.cs"
  - "Infrastructure/Agents/OwnServerEndpoints.cs"
  - "Infrastructure/Agents/McpServerEndpoint.cs"
  - "Infrastructure/Agents/ITunnelOpening.cs"
  - "Infrastructure/Agents/SessionReach.cs"
  - "Infrastructure/Agents/Mcp/McpClientManager.cs"
  - "Infrastructure/Agents/Mcp/ServerLink.cs"
  - "Infrastructure/Agents/Mcp/QualifiedMcpTool.cs"
  - "Infrastructure/Tunnels/RelayedOwnServers.cs"
  - "Infrastructure/Tunnels/TunnelListing.cs"
  - "Agent/App/ChannelConnectionHost.cs"
  - "Agent/App/TunnelApi.cs"
  - "Agent/Commands/**"
  - "Domain/DTOs/Tunnel/ConnectedServers.cs"
---

# A household's own servers in the agent

- A definition names one by bare name, with **no credential** (the relay presents the tunnel's). **Only `McpServerEndpoint.Of` reads a configured endpoint and only `McpClientManager.TransportFor` dials.**
- A tunnelled server's cache key is its full synthetic name: one household's prompts never serve another.
- **Unconnected, it is left out and named offline, never failing the session**: the one exception to ADR 0027, recorded here.
- A changed state rebuilds the session at a turn's start, never under a running turn. A session is compared by what it reached, not what was looked up (`ServerReach`).
- **The offline line rides the turn's user message, never the system prompt** (cached prefix).
- **A call in flight when its tunnel closes has an unknown outcome, never "not done"** (which invites a second run). Every hint says the model cannot retry by itself after its reply (user's decision).
- Paused: a call waits before any of it is sent; a session build never waits, and leaves the server out **whole**, never tools without mounts.
- **Key commands** reach every household's server of a name, each inside its own tunnel. Holders come from credentials, **not the registry**; retiring refuses unless every holder is online, or `--force`.

## A household's channel server

A channel endpoint naming a server name is **every household's server of that name**, each its own connection.

- **A message is believed for its connection's household alone**: any other verified household is refused `WrongHousehold` before anything is built. A turn acting for nobody through it is that household's, never the home's.
- A newer opening ends the old run before the new starts. **A pause ends no run.**
