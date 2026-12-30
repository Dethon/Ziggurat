---
paths:
  - "McpServerApps/**"
  - "Domain/Apps/**"
  - "Accounts/Apps/**"
  - "Accounts/Internal/AppSignInRedemption.cs"
  - "Agent/App/AppCallsApi.cs"
  - "Infrastructure/Agents/AppCallRunner.cs"
  - "Infrastructure/Agents/ViewerRegistryCache.cs"
  - "Infrastructure/Clients/Apps/**"
  - "Domain/Tools/FileSystem/Bridge/App*.cs"
  - "Domain/Tools/FileSystem/WriteMock.cs"
  - "Domain/Tools/FileSystem/Mocked*.cs"
  - "Domain/Security/CheckCallVerifier.cs"
  - "Domain/Prompts/Skills/apps.md"
  - "Domain/DTOs/Channel/AppTurn.cs"
  - "Domain/Monitor/AppTurns.cs"
  - "DockerCompose/apps-browser/**"
  - "DockerCompose/apps-runner/**"
  - "Tests/Integration/AppsRunner/**"
  - "Tests/Integration/McpServerTests/AppChecks*.cs"
---

# Built apps

- **A shared server, never in the tenant kit.** Only the household's own agents create or change a manifest.
- **The git directory is never inside the working tree** (a writable git dir runs code here); git runs only through `AppRepository`.
- **An app's source lives only in `/apps`** (user's decision, 2026-12-20): the sandbox tests and builds a copy remade from it.
- **A published app's changes are one conversation's until it publishes** (`WorkingCopies`, keyed by `ConversationContext.Workspace`); before the first publish all share the files.
- The household gate is taken before a copy's turn, never after, and is not re-entrant.
- A copy ends by a publish or the agent's sweep; the sweep's leaves a commit, so it skips the doubted-store guard (`KeptServer.Recoverable`).
- A deleted app's id stays taken, so nothing inherits its storage; deleting a shared app is refused.

## Serving

- **`AppsDomain` is never under the session cookie's domain**, and that cookie stays `SameSite=Lax`: the hub checks no `Origin`.
- Whoever may not open an app, an unknown label or an unpublished app: **one 404, byte for byte**. `AppAccess` is the one judgment.
- App sessions are **in memory by design**: a stored one could outlive a missed revocation.
- **What was checked is what runs**: outside code loads only from pinned package-version paths, never a CDN host whole (GitHub: a commit, never a tag).

## App spaces

- **The household's `spaces` section is the one truth.** Unreadable is neither the 404 nor open (503); a refusal is closed.
- **The approval binds every viewer, the author too, and covers an entry only by the same string.** With spaces unreadable the author's own app still opens, its writes withheld.
- `/internal/published-apps` and `/persons-apps` are reachable from `apps-browser`: their channel's signed assertion is all that closes them.

## App asks

- **An ask leaves nothing a later turn acts on** (user's decision, 2026-11-26): schedule and watch writes, `web_login` and `web_handoff` are refused whatever the whitelist, so an app's text never runs later as a full turn of the viewer.
- **A check's ask writes nowhere** (`MockedWrites`), chosen from its call token alone, never ambient.
- **The daily cap** is never lifted: an unreadable `app-asks` view refuses the ask. Published and preview are one count.
- **A page tool is the page's code, not the agent's**: called on the `apps` channel (`call_page_tool`) with nobody asked, told by its type, never its name. The page answers in requests of its own, so only `RunningAsks` holds the turn between them.
- `reply`, `failure` and `mockedWrites` ride only on the preview's answers (published viewers may be any member).

## Storage

An owner's limit goes up to the section's 5 GiB, which binds the operator too. **Unreadable meets the deployment's limit, never refuses** (user's decision, 2026-12-16), unlike an ask's cap.

## Notifications

- **A push goes only to the viewer who asked, on their own WebChat devices; the button in the app is the consent** (user's decisions, 2026-11-30), accepted because it reaches nobody else.
- The device store is WebChat's: the apps server only removes, by WebChat's rules (`RemoveUnchangedAsync`).
- Only what has ended ends anything (`AppStandings`); outages and suspensions are `NotNow`.
- **No app passes for WebChat**: the title starts with `AppNotification.Label`.
- **Nothing of a notification or an endpoint is logged**, a push failure's exception included.
- A viewer's settings are that person's alone (user's decision, 2026-12-01), so they need no approval.

## Background scripts

- **A background script changes nothing and has no assistant** (user's decision, 2026-12-01: "a notification must always be triggered by something deterministic, not an ai turn"): never give it `apps.ask`.
- A script published later needs no new consent (user's decision, 2026-11-30). Households share the runner's time; a script that keeps timing out runs less often, but a `Stalled` one counts for nothing (user's decision, 2026-12-01).
- `apps.fetch` judges every hop, then `PublicDialler`; its client is never an `IHttpClientFactory`'s, whose logs name addresses. **Nothing fetched, nor any address, is logged.**
- A run opens its state **before** its person is judged. No id of person, household or app reaches the runner.
- `ScriptStack`'s line offsets were measured on the real image: rerun its tests after a Deno or library change. A stack is cut before any pattern reads it.

## The app call API

- **Every call a page makes is `PageCalls`' to admit, bound, count and list**: a new kind is an `IPageCallKind`, never a route of its own.
- **A call is taken only from a page of that origin** (sibling apps are same-site), with the **served commit's** reach.
- `/internal/app-calls/` believes `MCP_SECRET_APPS` plus the viewer's `apps` assertion or a check's call token, never both.
- A read's mount is checked against `reads` per request: the cached registry is shared by every app of that agent and viewer. `AppWrite` judges every path, as spelled, before anything runs.
- **A page's write is no turn's** (user's decision, 2026-11-28): a schedule it writes fires as the viewer (`delegations.md`).
- Only the author's own error report keeps the page's text; a member's is reduced (`AppErrorReduction`).

## Checks

- **What a check's page did, and was refused, is the server's word (`CheckRecord`), never the page's.** `apps.writes()` waits on CDP's `Network.requestWillBeSent`: Playwright's request events come too late.
- **A publish says how the checks stand and never waits on them** (`CheckStanding`).
- A check runs on the call's own token, so `Checks:Deadline` (5 min; user, 2026-11-27) stays within `callTokens:refreshMargin`, and `ACTION_WITHIN` outlasts it.
- Past the concurrency limit a check waits for a slot (user, 2026-11-27); spans go on the passing clock, since WSL's wall clock steps.
- Without `--parallel`, files share the viewport's page in order, and apps rely on it.
- **Chromium is always sandboxed, never `--no-sandbox`**: a host refusing user namespaces is fixed on the host. Full Chromium: the headless shell ignores the secure-origin flag.
- `Checks:Browser:Gpu` is true exactly where the browser has the render node: an override removing the node turns it off.
- **An address an app chose is dialled through `PublicDialler` alone**, never over HTTP/3, which skips its callback.

## The apps runner

**A change to `launcher.mjs`, `bootstrap.mjs`, Deno or the container's limits reruns `Tests/Integration/AppsRunner` over thousands of rounds**: each failure is a few in a thousand. Check `Rss`, not `VmLck`. A script can read `bootstrap.mjs`: nothing in it is secret or security.
