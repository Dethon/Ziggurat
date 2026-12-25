---
paths:
  - "Accounts/Admin/**"
  - "Domain/DTOs/Admin/**"
  - "WebChat.Client/Pages/Admin/**"
  - "WebChat.Client/Layout/Admin*"
  - "WebChat.Client/State/Admin/**"
  - "WebChat.Client/State/Effects/Household*Effect.cs"
  - "WebChat.Client/Services/AdminService.cs"
  - "Dashboard.Client/Services/HouseholdsAdminService.cs"
  - "Tests/Integration/Accounts/AdminApiTests.cs"
  - "DockerCompose/caddy/Caddyfile"
  - "Tests/E2E/WebChat/Household*E2ETests.cs"
---

# The admin API and the admin area

- **No route under `/household` takes a household id**: it is the caller's assertion's. `AdminProtocol` spells every path.
- **The gate is middleware, not an endpoint filter**: minimal API binding runs before filters.
- **CSRF defence is the `X-Requested-With: ziggurat-admin` header**, which holds only while accounts registers **no CORS** (a sibling host is the same site under Lax). Only an `admin`-channel assertion is believed.
- **A secret is never answered; the change log never holds a value.**
- **`/accounts/verify*` is 404 on every host routing `/accounts/*`**, or a same-origin script reads an assertion from its headers; `/accounts/admin/*` is 404 on SexyTime's and Sugary's. E2E Caddyfiles mirror these blocks.
- The admin area is entered and left by a **full load** and uses `LoadSignedIn`, never `Initialize`, or the chat's live connection starts twice.

## Two owners

A save sends what it loaded; the route merges only what changed and answers 409 when both changed a field differently (user's decision, 2026-11-04). `SpaceDrafts` keeps loaded order, or renumbering conflicts every later space. A household's writes run one at a time (`OneChangeAtATime`).

## Tests

**E2E tests change nothing a turn reads in the home household** (every collection runs turns there, on its keys and caps): agents, members, apps and anything every open page hears run in the stack's second household (`PersonElsewhereAsync`); turn-visible effects belong in `AdminApiTests`.
