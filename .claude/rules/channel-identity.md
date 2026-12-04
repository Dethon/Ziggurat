---
paths:
  - "Accounts/Internal/**"
  - "Accounts/Links/TelegramLinks.cs"
  - "Infrastructure/Clients/Accounts/AccountsResolverClient.cs"
  - "Infrastructure/Clients/Accounts/AccountsClientConfig.cs"
  - "Domain/Contracts/IAccountResolver.cs"
  - "Domain/Contracts/ITelegramAccounts.cs"
  - "Domain/DTOs/Channel/TelegramLinking.cs"
  - "Domain/DTOs/Channel/SuspendedHouseholdAnswer.cs"
  - "Domain/Exceptions/HouseholdSuspendedException.cs"
  - "Tests/Integration/Accounts/IdentityResolutionTests.cs"
  - "Tests/Integration/Accounts/InternalCallersTests.cs"
  - "Tests/Integration/Accounts/SessionRefreshTests.cs"
  - "Tests/Integration/Accounts/AppSignInRouteTests.cs"
  - "Tests/Integration/Accounts/SuspensionCoverageTests.cs"
  - "Tests/Integration/Accounts/TelegramLinkingTests.cs"
  - "Tests/Integration/Accounts/TelegramGateTests.cs"
  - "Tests/Integration/Accounts/AccountsResolverClientTests.cs"
---

# The accounts service's internal API

## Resolving a channel identity

- **Service and `AccountsResolverClient` spell the wire separately**: change shapes and status codes on both sides.
- **No caller resolves a `signalr` person by account id** — only a live session's, or the hub's credential could mint anybody.
- `web-link` is 403 for the operator: their Telegram must not be a way onto the dashboard.
- **WebChat off means no Telegram person** (user's decision, 2026-12-04): `resolve` on `telegram` is 403 + `X-Ziggurat-Refusal: no-webchat`, `start` signs nothing, `of-account` 404; voice still resolves them.
- **Null is nobody; an outage throws**, so an outage is never taken for a stranger.

## Who may call

- Server to server only: bearer matched against `CALLERS__<host>`. **Each caller asks about its own channel alone** (`InternalCallers`), so a leaked credential mints only that channel's people.
- A household's voice server or web search is admitted by a live tunnel credential minted for that server name alone — a printer's is 403, since a resolution signs for anybody in the household.
- **Every Caddy host routing `/accounts/*` answers `/accounts/internal/*` 404 first** (`jwks` is outside the caller filter).
- `household-import` can make the operator: its credential stays empty but for the migration run.

## Suspended households

Neither somebody nor nobody: 423, never an assertion. The hub's `session` refresh still answers, deliberately, so the agent says "suspended" rather than "signed out". `SuspensionCoverageTests` fails on a route until its stance is placed.
