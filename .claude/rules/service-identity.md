---
paths:
  - "Domain/Security/Signing/**"
  - "Domain/Security/McpGateSettings.cs"
  - "Domain/Security/ServerAddress.cs"
  - "Domain/token-verification.json"
  - "Mcp.Hosting/CallTokenGate.cs"
  - "Mcp.Hosting/CallTurn.cs"
  - "Infrastructure/Agents/Mcp/CallTokens.cs"
  - "Infrastructure/Agents/Mcp/CallIdentity.cs"
  - "Infrastructure/Agents/Mcp/SigningClientTransport.cs"
  - "Agent/App/AgentKeysApi.cs"
  - "Agent/Commands/AgentCommand.cs"
  - "Tests/Unit/Domain/Security/Signing/**"
  - "Tests/TestSigningKeys.cs"
  - "Tests/TestJwks.cs"
  - "Tests/McpTestSecret.cs"
  - "Tests/TestAssertions.cs"
---

# Service identity: signing and verifying

**A claim nobody signed is not believed.** Accounts signs assertions, the agent call tokens and delegations.

- **`Mcp.Hosting` must never gain Infrastructure** (`Dockerfile.base-sdk`), so signing lives in Domain, with `JwksCache` taking its fetch as a delegate (no HTTP in Domain).
- **ES256**, not the spec's Ed25519: the BCL has none. Any header but `alg: ES256` with a `kid` is malformed, so `none`/HMAC never reach a key.
- **A refused token is nobody, never the guest.** Only a call token may name nobody (`sub` = `nobody`, the one subject without `tid`); the accounts service never signs one.
- `sid` rides the session check's assertion alone; the agent drops it.

## Keys

- **Retire only after the old key's last token has run out**: lifetime plus the verifiers' `ClockSkew` (`AgentCommand.RetireAfter`); retiring unpublishes every key but the current one.
- Verifier timing is the shared policy file `Domain/token-verification.json`.
- `Tests/TestSigningKeys.cs` has private keys in git; `DeploymentConformanceTests.TheTestSigningKeys_AreNeverShipped` keeps them out of shipped files.

## Call tokens

- **Audience is `ServerAddress.Name`** — the host, never the port — the same key `McpCredentials` uses; servers bind it as `MCP__AUDIENCE`. **`MCP__AUDIENCE` or `MCP__AGENTKEYSURL` empty refuses every tool call**; tunnelled servers get both over the tunnel.
- Lifetime 10 min, long because a check's page reads on its call's token up to `Checks:Deadline` (user, 2026-11-27, accepting the replay window).
- **`SigningClientTransport` wraps every MCP client the agent creates**, overwriting the `_meta` key, so no call leaves unsigned. `CallTokens` runs on `TimeProvider.System`, **not** the registered one, which the eval pins.
- **A context with no verified `Identity` is nobody, whatever principal it carries.**
- **`CallTurn.Turn` replaces the `_meta` principal and identity with the token's**; no tool reads `_meta` around it (`CallTurnConformanceTests`), and `Principal.Of` never reads `_meta`'s `UserId` as anybody.
- `CallTokenGate` filters `tools/call` alone, checked once on arrival; **no setting can switch it off**, the outpost included.
- Only the apps mount receives `call.VerifiedToken` (`CallHouseholdConformanceTests`).
- **The agent dials channels and asks the accounts service only after `ApplicationStarted`**, or their first key fetch fails and they refuse its calls until the refetch interval.
