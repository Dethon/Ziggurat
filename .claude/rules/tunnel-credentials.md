---
paths:
  - "Accounts/Tunnels/**"
  - "Accounts/Internal/TunnelVerification.cs"
  - "Accounts/Internal/InternalCallers.cs"
  - "Accounts/Commands/AccountsCommand.cs"
  - "Accounts/Admin/HouseholdServersAdmin.cs"
  - "Accounts/Admin/HouseholdSuspensionAdmin.cs"
  - "Domain/DTOs/Tunnel/TunnelCredentials.cs"
  - "Infrastructure/Clients/Accounts/TunnelCredentialClient.cs"
  - "Tests/Integration/Accounts/TunnelCredentialsTests.cs"
---

# Tunnel credentials

- Kept as SHA-256 alone (256 random bits: a slow hash buys nothing). **Revoked, never deleted**; several live ones per server let rotation have no gap. An owner's revoke matches household and id together.
- **The relay (`CALLERS__agent` alone) verifies on every open and every resume**: a resume id proves which server, not that it is still allowed. A refusal is 404 alone; anything else is an outage.
- Holders come from credentials, not the live registry: a closed tunnel's server still keeps its delegations. The home is always a holder.
- **The verify on every open keeps a revoked credential out**, not the Redis announcement (pub/sub reaches only current listeners). Revoking again republishes, so rerunning is the retry; with no Redis the command exits 1 and the revocation stands.
- Tests: pub/sub ignores the leased database, so a test reads only revocations naming its own credential.
