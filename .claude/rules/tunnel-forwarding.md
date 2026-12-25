---
paths:
  - "Infrastructure/Tunnels/TunnelForwarder.cs"
  - "Infrastructure/Tunnels/BrowsePages.cs"
  - "Infrastructure/Tunnels/RelayedCalls.cs"
  - "Infrastructure/Clients/Relay/**"
  - "Infrastructure/Clients/Voice/VoiceHubHttp.cs"
  - "Agent/App/BrowsePagesApi.cs"
  - "Agent/App/RelayedCallsApi.cs"
  - "Domain/DTOs/Tunnel/BrowsePage*.cs"
  - "Domain/DTOs/Tunnel/RelayedCallProtocol.cs"
---

# Forwarding into a household's tunnel

- **`TunnelForwarder`'s pools never use cookies**, or one person's claim cookie rides the next person's request. Forward with the base `HttpTransformer`, not `Default`: the live view needs Host and `X-Forwarded-Proto` as they came.
- Only the `mcp` tag's pool presents the tunnel credential.
- **A household's browse page is not trusted on the main origin**: its CSP is replaced by `BrowsePagePolicy`'s, and only a view cookie on exactly `Path=/browse/<household>` may be set. The server is sent only those cookies, the home's included.
- `BrowsePagePolicy`'s hash-pinned scripts keep LF line ends; when they change, the last release's hashes stay pinned one more release.
- **Another household's web search, the home's included, is never a fallback**; only a legacy link naming no household goes to the home's.
- **A shared server calls a household's through the agent's `/internal/relay/`**, never the network, with the credential its own `/mcp` asks for. Every request names its household; naming none is 403. Nothing of the deployment's reaches the household: caller name, household header and `X-Announce-Token` are withheld. Offline is **502**.
