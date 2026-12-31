---
paths:
  - "Mcp.Hosting/**"
  - "McpServer*/Program.cs"
  - "McpServer*/Modules/**"
  - "McpServer*/Settings/**"
  - "McpChannel*/Program.cs"
  - "McpChannel*/Modules/**"
  - "McpChannel*/Settings/**"
  - "Tests/Integration/McpServers/**"
  - "Domain/Security/ServerAddress.cs"
---

# MCP server hosting

- **`Mcp.Hosting` never references Infrastructure**; a server needing an adapter takes the reference itself. **Nothing shared references `Mcp.Tables`** (DuckDB's native library): a server with tables does, and its image builds it.
- **User secrets win over environment variables** (`docs/adr/0005`; reversing it silently switches off CapSolver, web push and Music Assistant in containers). A `required` setting fails startup on null only, never empty.
- **The host installs the `/mcp` gate, on exactly `"/mcp"`**: any other endpoint must carry its own token.
- **No credential follows a registration to an address of its choosing**: `McpCredentials` serves only endpoints the deployment's settings name. A server is keyed by `ServerAddress`, never a URL's host.
- **A pages listener keys on the arrival socket, never `RequireHost`** (the proxy passes the browser's Host through).
- **Who is calling travels as data, never ambient**: `call.Turn`/`call.Identity`/`call.Household`, from the verified token, never raw `_meta`.
- A file saved for a household is fetched only with a call token naming that household, from the turn's own conversation.
- **The Jev client holds the local-box rule and the bill**: nothing is sent for a `lemonade/` turn model, and no use checks that or publishes its usage itself.
- A new server is one row of `McpServerRegistrations.cs`, with a secret of its own (`MCP__SECRETS__<host>` at the agent).
