---
paths:
  - "Mcp.Hosting/**"
  - "McpServer*/**"
  - "McpChannel*/**"
  - "Tests/Integration/McpServers/**"
  - "Domain/Security/ServerAddress.cs"
---

# MCP Server Hosting

- **`Mcp.Hosting` never references Infrastructure**; a server needing an adapter takes the reference itself.
- **`BindSettings<T>()` is the only way a server reads configuration.** **User secrets win over environment variables** (`docs/adr/0005`; reversing it silently switches off CapSolver, web push and the Music Assistant action in containers). Only the outpost may add a source (`McpServerTableTests` names it). A `required` member fails startup on null only, never empty.
- **Every server uses `AddMcpHost`; the host installs the `/mcp` gate, not the server** — a tool believes the context `_meta` claims, so the caller must present a secret first. Each deployment server has its own secret (`MCP__SECRETS__<host>` at the agent, same variable both ends). **The gate guards exactly `"/mcp"`**: other endpoints hold no deployment secret and carry their own token.
- **No credential follows a registration to an address of its choosing**: `McpCredentials` serves only endpoints the deployment's settings name.
- **A server is keyed by `ServerAddress`, never a URL's host** (`ServerAddressConformanceTests`).
- **A pages listener keys on the arrival socket, never `RequireHost`** (the proxy passes the browser's Host through).
- The call-tool error filter is installed at most once (nested ones convert the cancellation the inner rethrows); a cancelled call propagates.
- **Who is calling travels as data, never ambient**: read through `call.Turn`/`call.Identity`/`call.Household`; the principal is the verified token's, never `_meta`'s. No server parses raw `_meta` (`CallTurnConformanceTests`); no `AsyncLocal`.
- `OpenConversations` at its ceiling forgets the longest-idle conversation, never refuses a new one. A file saved for a household is fetched only with a call token naming that household, from the turn's own conversation.
- **The Jev client holds the local-box rule and the bill**: `JudgmentRequest.Caller` is required; it sends nothing for a `lemonade/` turn model (`AbsenceReason.LocalTurn`) — no use checks for itself. Every answered judgment publishes the `TokenUsageEvent`; no use publishes its own.
- `McpServerRegistrations.cs` is the one server table: a new server is one row.
