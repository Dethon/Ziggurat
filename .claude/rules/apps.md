---
paths:
  - "McpServerApps/**"
  - "Domain/Apps/**"
  - "Domain/Agents/AgentCatalogBuilder.cs"
  - "WebChat.Client/wwwroot/push-handler.js"
  - "Tests/Integration/Fixtures/AppsServer.cs"
  - "Tests/Integration/McpServerTests/*Apps*"
  - "Tests/Unit/Domain/Apps/**"
  - "Tests/Unit/McpServerApps/**"
  - "Accounts/Apps/**"
  - "Accounts/Internal/AppSignInRedemption.cs"
  - "DockerCompose/caddy/Caddyfile"
  - "Agent/App/AppCallsApi.cs"
  - "Infrastructure/Agents/AppCallRunner.cs"
  - "Infrastructure/Agents/ViewerRegistryCache.cs"
  - "Infrastructure/Extensions/AppCallsExtensions.cs"
  - "Domain/Tools/FileSystem/Bridge/AppRead.cs"
  - "Domain/Tools/FileSystem/Bridge/AppWrite.cs"
  - "Domain/Tools/FileSystem/WriteMock.cs"
  - "Domain/Tools/FileSystem/MockedBackend.cs"
  - "Domain/Tools/FileSystem/MockedWrites.cs"
  - "Tests/Unit/Domain/Tools/FileSystem/MockedWritesTests.cs"
  - "Domain/Tools/FileSystem/Bridge/AppArguments.cs"
  - "Domain/Tools/FileSystem/Bridge/AppRefusals.cs"
  - "Domain/Tools/FileSystem/Bridge/AppCallAnswer.cs"
  - "Tests/Integration/Fixtures/AppCallsAgent.cs"
  - "Tests/Integration/Agents/AppReadsApiTests.cs"
  - "Tests/Integration/Agents/AppWritesApiTests.cs"
  - "Tests/Integration/Agents/AppWritesLaterTurnsTests.cs"
  - "Tests/Integration/Agents/ViewerRegistryCacheTests.cs"
  - "Domain/Security/CheckCallVerifier.cs"
  - "Tests/Integration/McpServerTests/AppChecks*.cs"
  - "Tests/Integration/Fixtures/PlaywrightBrowserServer.cs"
  - "DockerCompose/apps-browser/**"
  - "DockerCompose/apps-runner/**"
  - "Tests/Integration/AppsRunner/**"
  - "DockerCompose/seccomp/ziggurat-apps-browser.json"
  - "Accounts/Admin/HouseholdAppsClient.cs"
  - "Tests/Integration/McpServerTests/AppSpacesOverTheWireTests.cs"
  - "Infrastructure/Clients/Apps/**"
  - "Tests/E2E/WebChat/AppSpacesE2ETests.cs"
  - "Domain/Prompts/Skills/apps.md"
  - "Domain/Prompts/AppsSkill.cs"
  - "Domain/DTOs/Channel/AppTurn.cs"
  - "Domain/Monitor/AppTurns.cs"
  - "Tests/Integration/Agents/AppTurnAgentTests*.cs"
  - "Tests/Unit/Domain/Monitor/ChatMonitorAppTurnTests.cs"
---

# Built apps

Specs: `.scratch/app-spaces/`, `app-asks/`, `app-writes/`, `app-notifications/` (each `spec.md`).

- **A shared server, never in the tenant kit**; the `apps` feature is the operator's alone (`admin-operator.md`). Only the household's own agents (`agent-names`) create or change a manifest, never via the registered catalogue.
- **The git directory is never inside the working tree** (a writable git dir runs code here); git runs only through `AppRepository`, with no system/global config, hooks or signing.
- **An app's source lives only in `/apps`** (user's decision, 2026-12-20): the sandbox tests and builds in a copy remade from it (`sandbox.md`), which leaves out what an app's root lists that is the server's (`AppsFileSystem.Reserved`).
- The mount lists the caller's own apps alone, shared or not. A deleted app's id stays taken, so nothing inherits its storage; deleting a shared app is refused, and unreadable spaces delete nothing.

## Serving

- **`AppsDomain` is never under the session cookie's domain**; Caddy's `*.{$APPSDOMAIN}` site has no `forward_auth` and shares the domain with nothing (`DeploymentConformanceTests`). The pages listener keys on the arrival socket, never Host, and never serves `/mcp`.
- **The viewer is settled before the app is looked up**; whoever may not open it, an unknown label or an unpublished app: **one 404, byte for byte**. `AppAccess` is the one judgment of who opens what.
- App sessions are **in memory by design**: a stored one could outlive a missed revocation.
- **What was checked is what runs**: the CSP is the origin's own manifest's, narrowed to an app space's approval; outside code loads only from pinned package-version paths, never a CDN host whole (GitHub: a commit, never a tag). An app's icon goes in as a data-URI picture, never markup.

## App spaces

- **The household's `spaces` section is the one truth**; the apps server keeps no copy and reads only the views `InternalCallers` lists. Owners' side: `admin-owner-pages.md`.
- **Unreadable is neither the 404 nor open** (503 / `transient_dependency`); a refusal is closed.
- **The approval binds every viewer, the author too. An entry is covered only by the same string** (`/ha/light.kitchen/turn_on` approves no `/ha/light.*/turn_on`). Spaces unreadable or refused still open the author's own app, **its writes withheld**.
- `/internal/published-apps` and `/persons-apps` are reachable from `apps-browser`: their channel's signed assertion is all that closes them.

## App asks

- `/_ask` is settled exactly as a read. An image's type is sniffed from its bytes, never the page's word; images are handed only to turns of the ask's conversation in the app's household.
- **An ask leaves nothing a later turn acts on** (user's decision, 2026-11-26): schedule and watch writes, `web_login` and `web_handoff` are refused whatever the whitelist, so an app's text never runs later as a full turn of the viewer.
- **A check's ask writes nowhere** (`MockedWrites`), chosen from the check's call token alone and carried on each call's arguments, never ambient. `MockedWritesTests` fails on an offered file tool with no case.
- **A publish holds `model` to what the agent registered** (`AskModels`): the agent answers a patch it does not offer on its own model and tells only its log. Never registered is refused as unchecked, never taken; a rollback serves such a commit and says so.
- **The daily cap**: per app, published and preview one count, counted once nothing else refuses and given back if nobody listened. **Never lifted**: an unreadable `app-asks` view refuses the ask.
- **`reply`, `failure` and `mockedWrites` ride only on the preview's answers** (published viewers may be any member).

## Storage

- **An owner's limit of an app's own replaces the deployment's, up to the section's 5 GiB** (`AppStorageSection.MaxMebibytes`): the disk is the deployment's, so the ceiling binds the operator's command too.
- **Unreadable meets the deployment's limit, never refuses** (user's decision, 2026-12-16): editing goes on through an accounts outage, unlike an ask's cap.

## Notifications

- **An app never says where a push goes; it goes to the viewer who asked, on their own WebChat devices** (user's decision, 2026-11-30): a subscription the app's code handed over could be its author's.
- **The button in the app is the consent** (user's decision, 2026-11-30), accepted only because it reaches nobody but the viewer.
- Both rest on the apps domain being outside the session cookie's and that cookie being `SameSite=Lax`: the hub checks no `Origin`, so keep both.
- **The device store is WebChat's**: the apps server adds nothing and removes only by WebChat's rules (`RemoveUnchangedAsync`).
- **Only what has ended ends anything** (`AppStandings`): an ended session its devices, ended access the choice; outages, suspensions or an unreadable feature are `NotNow`.
- **No app passes for WebChat**: the title starts with `AppNotification.Label`, never the app's name. **Older `push-handler.js` workers read only `title`, `body` and `url`: keep them.**
- **Nothing of a notification or an endpoint is logged**, a push failure's exception included.
- **A viewer's settings** are that person's alone (user's decision, 2026-12-01), so they need no approval; a change letting anybody else read them ends that.

## Background scripts

- After a server rollback, an app naming `background` serves nothing (older servers refuse the field).
- **A background script changes nothing and has no assistant** (user's decision, 2026-12-01: "a notification must always be triggered by something deterministic, not an ai turn"): never give it `apps.ask` or anything letting a model decide what is told.
- Only the served commit's script runs on the timer; one published later needs no new consent (user's decision, 2026-11-30).
- **Households share the runner's time, not its turns** (user's decision, 2026-12-01). A script that keeps timing out runs less often (`RunPaces`, same decision), but a `Stalled` one counts for nothing: an outage must not leave alerts slow.
- **`Background:Deadline` 5 s, each call 3 s** (user's decision, 2026-12-01).
- **`apps.fetch` judges every hop**, each redirect included, then `PublicDialler`. Its client is never an `IHttpClientFactory`'s, whose logs name addresses: **nothing fetched, nor any address, is logged**.
- A run opens its state **before** its person is judged: keep that order. No id of person, household or app reaches the runner.
- `ScriptStack`'s line offsets were **measured on the real image: rerun its tests after a Deno or library change**. **A stack is cut before any pattern reads it**: one made to be slow held every run up for most of a minute.

## App sign-in

- **The state must equal the `__Host-app-sign-in` cookie before the code is redeemed** (a code sent to another browser is neither believed nor spent). Accounts side: `accounts.md`, "The app sign-in".
- A renewal naming nobody or anybody else ends the session; an outage ends nothing.

## The app call API

- **`POST /_vfs/*` only from a page of that origin**: sibling apps are same-site and carry the cookie. Forwarded with the **served commit's** reach, so a tree edit widens nothing until published.
- The agent's `/internal/app-calls/` believes `MCP_SECRET_APPS` (never the agent API's secret) plus the viewer's `apps` assertion or a check's call token, never both.
- **A read's mount is checked against `reads` per request**: the cached registry is shared by every app of that agent and viewer.
- **`AppWrite` judges every path before anything runs**, covered by a pattern **as spelled**; `.`/`..` are refused since `**` would cover a climb.
- **A page's write is no turn's** (user's decision, 2026-11-28): a schedule it writes fires as the viewer (`delegations.md`).
- **A check's write is a validated no-op**, chosen from the verified call token alone; the preview's real writes stay real.

## Checks

- **What was written is the server's word, never the page's** (`CheckWrites`). `apps.writes()` waits on CDP's `Network.requestWillBeSent`; Playwright's request events come too late. No sleep, no poll.
- **A publish says how the checks stand on what it serves and never waits on them** (`CheckStanding`): a file's outcome counts on the code it ran on (`AppCode`: every file but `checks/` and the top `README.md`). A check reads the tree through an index and object store of its own, never the repository's.
- **Nothing is minted**: a check runs on the call's own token, so `Checks:Deadline` (5 min; user, 2026-11-27: a game's checks ran past 30 s) stays within `callTokens:refreshMargin`, and `ACTION_WITHIN` outlasts it (`DeploymentConformanceTests`).
- **Past the concurrency limit a check waits for a slot** (user, 2026-11-27: two builders in one household refused each other), timed on the passing clock: WSL steps wall-clock by a second or more.
- **A check's answer says what it took of its deadline**, counted from the ask as the deadline is, and a `--parallel` check's summed assertion time as together (2026-12-19: a game's 90 files read "assertions took 640 s" from a check that ended in under 200 s of its 5 min).
- **`--parallel` gives each assertion a page, a session and a `CheckWrites` of its own**: a record keeps what arrives under the one page open now, so two pages never share one. Without the flag, files share the viewport's page in order, and apps rely on it. `Checks:ParallelPages` bounds such pages over the whole server, which shares its processors with voice and chat.
- **Chromium is always sandboxed — never `--no-sandbox`**; a host refusing user namespaces is fixed on the host. Full Chromium: the headless shell ignores the secure-origin flag. Closing the one shared Playwright driver ends every check's browser.
- **`apps-browser`** needs `run-server --unsafe` (else `args` and `chromiumSandbox` are dropped), listens on port 10080 (Chromium-restricted, so no page dials it), holds nothing but the host's render node (render group alone), and is `internal: true` with `mcp-apps` alone.
- **`Checks:Browser:Gpu` is true exactly where the browser has the render node**, so every override removing the node turns it off; `--ignore-gpu-blocklist` stays, since a node it cannot open then falls back to Mesa's software renderer rather than no WebGL. Mesa's EGL comes from bookworm-backports (bookworm's predates the host's GPU).
- **An address an app chose is dialled through `PublicDialler` alone**: resolved once, every address public, dialled at the judged address (no DNS rebinding); never over HTTP/3, which skips the callback. The CONNECT-only egress proxy is the browser's one way out.

## The apps runner

Pinned by `DeploymentConformanceTests`. **A change to `launcher.mjs`, `bootstrap.mjs`, Deno or the container's limits reruns `Tests/Integration/AppsRunner` and the thousands of rounds of `.scratch/app-notifications` ticket 01**: each failure is a few in a thousand.

- **A script is never a file nor a module**: Deno loads imports without asking read permission, so a script run as a file read another's. A script can read `bootstrap.mjs`: nothing secret in it, and nothing in it is security.
- **Memory is bounded by the container**, by four things together, none enough alone:
  - Deno's files are locked in memory before each script: unlocked, as their first reader, the deployed runner re-read Deno without end and stalled the machine. Check `Rss`, not `VmLck`;
  - the launcher is exempt (`oom_score_adj: -1000`): with a score only lower, the kernel ended it too;
  - a process waits for the last one's memory before becoming Deno, and a script goes only to a process that said it is ready.

## Runtime errors

- **Only the author's own report keeps the page's text**; a member's is reduced (`AppErrorReduction`) to nothing past the approved reach. A failed ask or write never reports its text, images or content.
