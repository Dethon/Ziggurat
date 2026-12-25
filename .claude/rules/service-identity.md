---
paths:
  - "Domain/Security/Signing/**"
  - "Domain/Security/McpGateSettings.cs"
  - "Domain/token-verification.json"
  - "Mcp.Hosting/CallTokenGate.cs"
  - "Mcp.Hosting/CallTurn.cs"
  - "Infrastructure/Agents/Mcp/Call*.cs"
  - "Infrastructure/Agents/Mcp/SigningClientTransport.cs"
  - "Agent/App/AgentKeysApi.cs"
  - "Agent/Commands/**"
  - "Accounts/Signing/**"
  - "Tests/TestSigningKeys.cs"
  - "Tests/TestJwks.cs"
---

# Service identity: signing and verifying

**A claim nobody signed is not believed.** Accounts signs assertions; the agent, call tokens and delegations.

- **ES256**: the BCL has no Ed25519. Any header but `alg: ES256` with a `kid` is malformed.
- **A refused token is nobody, never the guest**, and a context with no verified `Identity` is nobody whatever principal it carries. Only a call token may name nobody.
- **Retire a key only after its last token has run out**: lifetime plus the verifiers' `ClockSkew`. Retiring unpublishes every key but the current one.

## Call tokens

- **Audience is `ServerAddress.Name`**: the host, never the port. **`MCP__AUDIENCE` or `MCP__AGENTKEYSURL` empty refuses every tool call**; tunnelled servers get both over the tunnel.
- Lifetime 10 min, long because a check's page reads on its call's token (user's decision, 2026-11-27, accepting the replay window).
- **`SigningClientTransport` wraps every MCP client the agent creates**, so no call leaves unsigned. `CallTokens` runs on `TimeProvider.System`, **not** the registered one, which the eval pins.
- **No tool reads `_meta` around `CallTurn`**, and no setting can switch `CallTokenGate` off.
- **The agent dials channels and asks accounts only after `ApplicationStarted`**, or their first key fetch fails and they refuse its calls until the refetch interval.
