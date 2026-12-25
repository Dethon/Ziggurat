---
paths:
  - "Accounts/Internal/**"
  - "Accounts/Links/TelegramLinks.cs"
  - "Infrastructure/Clients/Accounts/Accounts*.cs"
  - "Domain/Contracts/IAccountResolver.cs"
  - "DockerCompose/caddy/Caddyfile"
  - "Domain/Contracts/ITelegramAccounts.cs"
---

# The accounts service's internal API

- **Service and `AccountsResolverClient` spell the wire separately**: change shapes and status codes on both sides.
- **Null is nobody; an outage throws**, so an outage is never taken for a stranger.
- **Each caller asks about its own channel alone** (`InternalCallers`), so a leaked credential mints only that channel's people. No caller resolves a `signalr` person by account id, only a live session's.
- A household's server is admitted by a live tunnel credential minted for that server name, voice and web search alone: a resolution signs for anybody in the household.
- **WebChat off means no Telegram person** (user's decision, 2026-12-04): `no-webchat`; voice still resolves them. `web-link` is 403 for the operator: their Telegram must not be a way onto the dashboard.
- **Every Caddy host routing `/accounts/*` answers `/accounts/internal/*` 404 first.**
- `household-import` can make the operator: its credential stays empty but for the migration run.
- A suspended household is neither somebody nor nobody: 423, never an assertion (`admin-operator.md`, "Suspension").
