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

- A definition names a household server by bare name, with **no credential** (the relay presents the tunnel's). **Only `McpServerEndpoint.Of` reads a configured endpoint and only `McpClientManager.TransportFor` dials**: nothing else tests `IsServerName` or presents a credential by hand.
- The household travels as data; own servers are resolved at **every turn's start**.
- A tunnelled server's cache key is its full synthetic name: one household's prompts never serve another.
- A registry read outside any conversation never resolves outposts.

## Offline servers

**An exception to ADR 0027 for tunnel endpoints only, recorded here, not in the ADR**: an unconnected household server is left out and named offline, never failing the session.

- A changed state (online, generation, withheld) rebuilds the session at a turn's start, never under a running turn; safe only because a group's turns run one at a time.
- **The offline line rides the turn's user message, never the system prompt** (cached prefix).
- **A call in flight when its tunnel closes has an unknown outcome, never "not done"** (which invites a second run); later calls that turn are not sent (`ServerLink`). **Every hint says the model cannot retry by itself after its reply** (user's decision, pass 19: it had promised impossible retries).

### A paused server

- **A call waits before any of it is sent**: a stop or close while waiting means nothing was sent.
- **A session build never waits out a pause**; it leaves the server out **whole**, never tools without mounts.
- **A session is compared by what it reached, not what was looked up** (`ServerReach`): a server dropped mid-build counts offline, so the next connected turn rebuilds though the generation is the same.

## Key commands

**The key commands reach every household's servers the same way**: a server name means every household's server of that name, each only inside its own tunnel. Holders come from credentials, **not the registry**. **Retiring keys refuses** unless every holder is online, or `--force`.

## A household's channel server

A channel endpoint naming a server name is **every household's server of that name**, each its own household's connection; the household (and whether it is the home) comes from accounts, never a setting.

- A newer opening ends the old run before the new starts. **A pause ends no run.**
- **A message is believed for its connection's household alone**: any other verified household (assertion, delegation, or the server's word) is refused `WrongHousehold` before anything is built.
- A turn acting for nobody through a household's server is **that household's**, never the home's. **A conversation is one household's**; another's message naming it is refused before it joins.
