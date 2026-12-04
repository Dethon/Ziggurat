---
paths:
  - "Accounts/Admin/**"
  - "Domain/DTOs/Admin/**"
  - "Domain/Security/AppChannels.cs"
  - "WebChat.Client/Pages/Admin/**"
  - "WebChat.Client/Layout/AdminLayout.razor"
  - "WebChat.Client/Layout/AdminArea.cs"
  - "WebChat.Client/Components/AdminEntry.razor"
  - "WebChat.Client/Components/Admin/**"
  - "WebChat.Client/State/Admin/**"
  - "WebChat.Client/State/Effects/Household*Effect.cs"
  - "WebChat.Client/Services/AdminService.cs"
  - "WebChat.Client/Contracts/IAdminService.cs"
  - "Dashboard.Client/Services/HouseholdsAdminService.cs"
  - "Tests/Integration/Accounts/AdminApiTests.cs"
  - "Tests/E2E/WebChat/Household*E2ETests.cs"
---

# The admin API and the admin area

- **No route under `/household` takes a household id** — it is always the caller's assertion's. Never hand-write a path; `AdminProtocol` spells them.
- **The gate is middleware, not an endpoint filter**: minimal API binding runs before filters and the caller would bind null.
- **CSRF defence is the `X-Requested-With: ziggurat-admin` header**, holding only while the accounts service registers **no CORS** (a sibling host is the same site under Lax). Then only an `admin`-channel assertion is believed, never the plain headers or the cookie.
- Section saves go through `HouseholdConfigStore.SaveAsync` like `set-household-config`. **A secret is never answered.**
- **The change log names what changed, never a value** — no characters of a key, token or link.

## Two owners

A whole-section save sends what it loaded; the route merges only what changed (spaces by slug, app caps by app id) and answers 409 when both changed a field differently (user's decision, 2026-11-04). `SpaceDrafts` keeps loaded order, or renumbering conflicts every later space. A household's writes run one at a time (`OneChangeAtATime`); the operator's apps-feature route takes that turn too.

## The proxy

- `/accounts/admin/*` is reached only through `forward_auth` `channel=admin`; SexyTime's and Sugary's hosts answer it 404, since their unchecked `/accounts/*` would pass it.
- **`/accounts/verify*` is answered 404 on every host routing `/accounts/*`**: a same-origin script could otherwise read an assertion from its headers, and only accounts may ever receive an `admin` one.
- E2E Caddyfiles mirror these blocks.

## The admin area

Entered and left by a **full load** (`AdminArea.Enter`/`BackToChat`), and `AdminLayout` uses `LoadSignedIn`, never `Initialize`: either way the chat's live connection would start twice.

## Tests

- **E2E tests change nothing a turn reads in the home household** (every collection runs turns there); turn-visible effects are tested at seam 1 (`AdminApiTests`).
- A change every open page hears (people, agents) runs in the stack's second household (`PersonElsewhereAsync`).
