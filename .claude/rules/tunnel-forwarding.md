---
paths:
  - "Infrastructure/Tunnels/TunnelForwarder.cs"
  - "Infrastructure/Tunnels/OpenTunnel.cs"
  - "Infrastructure/Tunnels/BrowsePages.cs"
  - "Infrastructure/Tunnels/RelayedCalls.cs"
  - "Infrastructure/Clients/Relay/**"
  - "Infrastructure/Clients/Voice/VoiceHubHttp.cs"
  - "Mcp.Hosting/Tunnel/RelayCredential.cs"
  - "Agent/App/BrowsePagesApi.cs"
  - "Agent/App/RelayedCallsApi.cs"
  - "Domain/DTOs/Tunnel/BrowsePagePath.cs"
  - "Domain/DTOs/Tunnel/BrowsePagePolicy.cs"
  - "Domain/DTOs/Tunnel/RelayedCallProtocol.cs"
  - "DockerCompose/docker-compose.yml"
  - "DockerCompose/caddy/Caddyfile"
  - "Tests/Integration/Tunnels/BrowsePagesTests.cs"
  - "Tests/Integration/Tunnels/RelayedCallsTests.cs"
  - "Tests/Integration/Tunnels/TunnelledVoiceHub.cs"
---


# Forwarding into a household's tunnel

- **`TunnelForwarder`'s pools never use cookies**, or one person's claim cookie rides the next person's request. Forward with the base `HttpTransformer`, not `Default`: the live view needs Host and `X-Forwarded-Proto` as they came.
- Only the `mcp` tag's pool presents the tunnel credential.

## Browse pages

- `/browse/*` goes to the agent, never to the web search container (`DeploymentConformanceTests`).
- **A household's page is not trusted on the main origin** (same-origin with chat and admin): its CSP is replaced by `BrowsePagePolicy`'s, `Clear-Site-Data` dropped, and only a view cookie on exactly `Path=/browse/<household>`, no `Domain`, may be set.
- **The server is sent only the view cookies**, never the origin's other cookies or `Authorization`, the home's included.
- The hash-pinned scripts keep LF line ends; when they change, the last release's hashes stay pinned one more release.
- **Another household's web search, the home's included, is never a fallback**; only a legacy link naming no household goes to the home's.

## A shared server's calls to a household's server

Through the agent's `/internal/relay/`, never the network; the proxy routes nothing under `/internal`.

- The caller presents the credential its own `/mcp` asks for (the agent's `MCP__SECRETS__<name>`); the endpoint has no secret of its own. Its reach is `RelayedCalls`' list, on the Kestrel-normalised path.
- **Every request names its household**; naming none is 403, never the home's. It is believed on the caller's credential (an agent-signed proof is not built).
- **Nothing of the deployment's reaches a household**: caller name, household header and `X-Announce-Token` are withheld (the server knows the relay by `RelayCredential`).
- Offline is **502**, which `VoiceHubHttp` reads as the hub unreachable.
