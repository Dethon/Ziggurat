---
paths:
  - "McpServerApps/**"
  - "Domain/Apps/**"
  - "Tests/Integration/Fixtures/AppsServer.cs"
  - "Tests/Integration/McpServerTests/*Apps*"
  - "Tests/Unit/Domain/Apps/**"
  - "Tests/Unit/McpServerApps/**"
  - "Accounts/Admin/HouseholdFeaturesAdmin.cs"
  - "Accounts/Apps/**"
  - "Accounts/Internal/AppSignInRedemption.cs"
  - "DockerCompose/caddy/Caddyfile"
  - "Agent/App/AppCallsApi.cs"
  - "Infrastructure/Agents/AppCallRunner.cs"
  - "Infrastructure/Agents/ViewerRegistryCache.cs"
  - "Infrastructure/Extensions/AppCallsExtensions.cs"
  - "McpServerApps/Serving/AgentCalls.cs"
  - "Domain/Apps/AppCalls.cs"
  - "Domain/Tools/FileSystem/Bridge/AppRead.cs"
  - "Domain/Tools/FileSystem/Bridge/AppWrite.cs"
  - "Domain/Tools/FileSystem/WriteMock.cs"
  - "Domain/Tools/FileSystem/MockedBackend.cs"
  - "Domain/Tools/FileSystem/MockedWrites.cs"
  - "Tests/Unit/Domain/Tools/FileSystem/MockedWritesTests.cs"
  - "Domain/Tools/FileSystem/Bridge/AppArguments.cs"
  - "Tests/Integration/Fixtures/AppCallsAgent.cs"
  - "Tests/Integration/Agents/AppReadsApiTests.cs"
  - "Tests/Integration/Agents/AppWritesApiTests.cs"
  - "Tests/Integration/Agents/AppWritesLaterTurnsTests.cs"
  - "Tests/Integration/Agents/ViewerRegistryCacheTests.cs"
  - "Domain/Security/CheckCallVerifier.cs"
  - "Tests/Integration/McpServerTests/AppChecksTests.cs"
  - "Tests/Integration/Fixtures/PlaywrightBrowserServer.cs"
  - "DockerCompose/apps-browser/**"
  - "DockerCompose/seccomp/ziggurat-apps-browser.json"
  - "Domain/Apps/PublishedApps.cs"
  - "Accounts/Admin/HouseholdAppsClient.cs"
  - "Tests/Integration/McpServerTests/AppSpacesOverTheWireTests.cs"
  - "Infrastructure/Clients/Apps/**"
  - "Tests/E2E/WebChat/AppSpacesE2ETests.cs"
  - "Domain/Prompts/Skills/apps.md"
  - "Domain/Prompts/AppsSkill.cs"
  - "Domain/DTOs/Channel/AppTurn.cs"
  - "Domain/Monitor/AppTurns.cs"
  - "Tests/Integration/Agents/AppTurnAgentTests.cs"
  - "Tests/Unit/Domain/Monitor/ChatMonitorAppTurnTests.cs"
---

# Built apps: the apps server and `/apps`

Spec: `.scratch/app-spaces/spec.md`. A **built app** is a web app an agent built, kept as a git repository
by the apps server (`McpServerApps`, container `mcp-apps`); its **app manifest** is its `app.json`, its
**preview** its working tree.

## The server

- **A shared server, never in the tenant kit** (`sharedServers.apps`), withheld by the household's **`apps`
  feature**, off by default and the operator's alone: an owner's features save strips it
  (`HouseholdFeaturesAdmin`), since the server spends the deployment's shared storage (`admin-operator.md`,
  "The apps feature").
- **Each call acts for the call token's person** (`Principal.Of(caller.Conversation)?.Account`); nobody or
  the guest is `permission_denied` on every operation, never an empty list.
- **Only the household's own agents create or change a manifest**: the turn's `AgentId` must be in the
  `agent-names` view (`ICallHousehold.AgentNamesAsync`); no accessor is a refusal, never a fallback to the
  registered catalogue (a person's registered agent resolves for its owner alone).
- **The git directory is never inside the working tree** (a writable git dir runs code here). Git runs
  through `AppRepository` alone: argument lists, no system/global config, hooks or signing, empty
  `--template=`, a deadline, `add --all --force` with conversions unset, a model's revision after
  `--end-of-options`. The volume (`<household>/<id>/`: `app.meta.json`, `git/`, `tree/`, `checks/`,
  `errors`, `asks`) is laid out on `BuiltAppStore`; a deleted app leaves a `.removed/<id>` tombstone, and asks'
  images wait in `.uploads/` beside the households.
- **Ids** (`BuiltAppId`): cryptographic, unique across households; the repository and the link
  (`<slug>-<id>[-preview].<AppsDomain>`) are named by id, so a rename keeps links. `AppsDomain` (compose
  `x-apps-domain`, shared by `mcp-apps` and `caddy`) is never under the session cookie's domain. A quota
  refusal names the limit and its value.
- **The `apps` skill** (`Domain/Prompts/Skills/apps.md`) is served by this server, so it reaches exactly the
  agents offered `/apps`; `AppsSkillTests` holds every name it teaches to the code — every manifest field,
  library export (and `apps.writes`, on `apps` alone), `apps.ask` option and answer key (never the preview's
  `mockedWrites`, which no page reads: it teaches `askWrites`), every code `AppAsks` spells, a malformed ask's
  and the library's own (not the deleted-app race's `not_found`), every write call's arguments and options, an
  edit's keys, a run's answer, the schedules and watches patterns it teaches (each covering an entry and its
  file), `CheckWrite`'s and `CheckAskWrites`' fields, the two summary lines and every errors kind — and every
  ask and write limit it states (`Writes:PerSessionPerMinute`, the 64 KiB body) to the shipped settings, so
  changing a limit changes the sentence.
- **Create, rename, delete, publish and rollback run one at a time per household**
  (`BuiltAppStore.OneAtATimeAsync`).

## The mount

- **One filesystem, `apps`** (`AppsFileSystem`), declared by overriding
  (`FileSystemServerConformanceTests`). It lists **the caller's own apps** alone; another member's are not
  found, shared or not. A slug is at most `AppsFileSystem.SlugLength` (one DNS label with the preview
  suffix), unique per author.
- **Creating an app is writing `/<slug>/app.json`**, and `AppManifest.Parse` judges it whole **on every way
  in** (create, overwrite, edit applied in memory first); a blob write, copy or move onto it is refused, and
  it goes only with its directory. `connect` entries are bare `https` origins; `writes` entries
  `AppManifest.IsWritePattern` (below).
- Moving `/<slug>` to `/<new-slug>` renames the app; every other move stays within one app, and copies go
  only between the caller's own apps.
- **Refused writes**: under `node_modules/` (hint: build in the sandbox, copy the output), any `.git`
  segment (hidden from listings too), and the reserved root names (the action files, `errors`, `.checks`).
- **Action files** are a closed catalog (`AppActions`; unknown is exit 127): `publish`, `history`,
  `rollback` (moves the served pointer only; history is never rewritten), `check` ("Checks"). A publish of
  an app space asking beyond its approval (reads, origins, servers or write patterns) says what waits on an owner, read after the household lock; spaces
  unreadable or refused say it could not be checked, and the publish stands.
- **Deleting an app the household shares as an app space is refused** `permission_denied`, naming the space;
  spaces unreadable delete nothing (`transient_dependency`), refused delete nothing (`permission_denied`).
  `AppSharing` is the one spaces reader for the delete, the publish and an origin's access.

## Serving built apps

- **Two listeners** (`AppListeners`: `/mcp` 8080, origins 8081). `AppPagesListener` keys on the arrival
  socket, never Host; the pages listener serves app origins alone, never `/mcp`. Caddy's `*.{$APPSDOMAIN}`
  site has **no `forward_auth`**, and nothing else of the deployment is on that domain
  (`DeploymentConformanceTests`).
- **The app is the Host's label, by id** (`AppOrigin.Parse`); the slug is ignored.
- **Who opens what** (`AppPages.AccessAsync`, settled for pages, reads, asks and reports alike by
  `AppPages.SettleAsync`): the published origin to its author and, while an app space, every member of its
  household; the preview to its author alone. **The viewer is settled before the app is looked up**, so a
  sessionless page goes to sign in whether or not the app exists. Anyone who may not open it, an unknown
  label, a non-GET (but the `/_vfs/*`, `/_ask` and `/_errors` POSTs), an unpublished app: **one 404, byte for byte**,
  under `AppContentPolicy.Closed`.
- **App sessions** (`AppSessions`): a host-only `__Host-app-session` cookie opens one `AppOrigin` (never
  published and preview both) until `Sessions:Lifetime`, keeping the accounts `sid` and the latest `apps`
  assertion. **In memory**, indexed by person: a stored session could outlive a missed revocation; a restart
  costs a re-sign-in.
- **What is served**: published, the served commit's files under that commit's manifest `root`; preview, the
  working tree under the tree's manifest, no links followed. `.`/`..`/`.git` segments are 404; a navigation
  to a missing path is the root `index.html`.
- **Every answer carries `AppContentPolicy.For(manifest, Cdns, pinned)`** for the origin's own manifest (an
  app space's narrowed to its approval) — **what was checked is what runs**: `script-src`, `style-src` and
  `font-src` name no CDN host whole, only the pinned code's package-version directories on a `Cdns` origin
  (`PinnedCode.Sources`; a path that could end a source or directive is refused whole); another package or
  version is refused. Published uses the commit's `BuiltApp.Pinned[commit]`, recorded at publish (none
  recorded loads no outside code); the preview finds it per answer, so a check sees a refused import.
  `img-src` keeps `Cdns` whole (an image runs nothing). Inline import maps by hash (`InlineImportMaps`) are
  the one inline script; every answer also carries `nosniff` and `no-referrer`. Residual: a pinned address
  that redirects lands anywhere on that CDN host (integrity still holds).
- **`./publish` pins outside code** (`OutsideCodePinning`): an outside script, module preload, stylesheet or
  import-map entry without an exact version and `integrity` refuses the publish, naming each; a GitHub
  (`/gh/`) address pins a whole commit, never a tag (`PinnedCode.HasExactVersion`). Imports inside
  JS modules are not read, since the policy refuses any outside the pinned set.
- **`/_app/` is the server's** (`AppOriginFiles`: manifest, icon, worker with `Service-Worker-Allowed: /`,
  registration, client library), never shadowed by an app file; every `.html` gets its tags first in
  `<head>`, the manifest link `crossorigin="use-credentials"` since the manifest is behind the session.
  That link comes first, so a manifest of the app's own is never the one installed.
- **The icon** (`/_app/icon.svg`) is `SpaceIcon`'s frame with its corner badge, around the manifest's `icon`
  (an SVG the origin serves, `AppIcon`: put in as a data-URI picture, never markup) or else the accent
  colour's drawing. SVG only, one drawing for every size. `./publish` refuses an `icon` that is no file
  under the served root (a link counts as none) or no whole `<svg>` document of 256 KiB at most; a preview
  whose file is not there yet draws the accent's. `./check` saves it as it installs (`icon-512.png`,
  `icon-64.png`), drawn by its own browser from the working tree, so the agent sees it with no rasterizer.
- **The worker**: a published origin's answers carry `X-App-Version` (served commit, base policy, this
  build), embedded in the worker, which keeps the app's files **cache first under that version** — a
  publish, a narrowed approval or a new build is new worker bytes, and the new worker drops every other
  `app-files-*` cache. **A navigation reaches the server first**; the kept page answers only when the
  network fails; a page served at another version loads from the network until the new worker takes over.
  The preview is network first. `/_vfs/`, `/_ask`, `/_errors`, `/_app/sign-in` and `/_app/sw.js` are never cached.
  Residual: a shell opened offline after a narrowing runs the old policy until it is back online.
- **A deleted app's origin**: navigations a 410, `/_app/sw.js` a worker that clears, unregisters and
  reloads. Its id stays taken (`BuiltAppStore.IdTaken`), so no later app inherits its storage.

## App spaces

An **app space** is a household space sharing a published app (`HouseholdSpace.AppId`; owners' side in
`admin-owner-pages.md`, the hub's in `chat-hub.md`).

- **The household's `spaces` section is the one truth**; the apps server keeps no copy. `mcp-apps` may read
  that view, `app-asks` and `agent-names` alone (`InternalCallers`), on the call token for the mount and on **the
  viewer's own `apps` assertion** for an origin (`CallHousehold.OfPerson`), kept a minute or until a save is
  heard.
- **Access**: the author always; anyone else must be of the app's household (`tid` equal), on the published
  origin, holding an assertion (a check's session never), with the app in the section. **Unreadable is
  unchecked** (a page's 503, a read's `transient_dependency`), never the 404 and never open; **a refusal is
  closed**.
- **A disabled member** is closed by their sessions ending (`SessionsEnded` → `EndAll`) or, if that is
  missed, by the next renewal answering nobody.
- **The approval holds** (`HouseholdSpace.Approved`, an `AppReach`: `reads`, `connect`, the servers its
  `asks` may use and its `writes`): while shared, the published origin grants **every viewer, its author too**, only the
  served manifest's reach `Within` it (`AppPages.ServedAsync` narrows once, for both policies, the reads,
  the writes and an ask's servers); a read or write `Beyond` it is `permission_denied` naming an owner's
  approval. **Every entry is covered only by the same string**: an approved write pattern covers that
  pattern as written, never a broader or narrower one (`/ha/light.kitchen/turn_on` approves no
  `/ha/light.*/turn_on`), and `Problems` judges approved patterns by `AppManifest.IsWritePattern`. No approval grants nothing. **Accounts never closes an
  author's own app**: spaces unreadable or refused open it under its whole manifest (their own data only;
  its writes too, which act as the author, as the preview's do).
- **The listing** `GET /internal/published-apps` (`PublishedAppsListing`) and **a person's apps** `GET
  /internal/persons-apps` (`PersonsAppsListing`) sit on the MCP listener outside `/mcp`'s gate, never routed
  by Caddy nor answered on the pages listener. Each believes only an assertion the accounts service signs
  for its own channel: `AppChannels.PublishedApps` naming an `owner` (`HouseholdAppsClient`; 401 else, 403 a
  member), `AppChannels.PersonsApps` for the chat hub's session refresh alone (`PersonsAppsClient`,
  `APPSURL`). Each answers the assertion's household alone, `no-store`; a person's apps give a shared id no
  more than its link and name, and read no spaces. `apps-browser` reaches this listener, so the assertion is
  all that closes them.

## App asks

Spec `.scratch/app-asks/spec.md`; wire `Domain/Apps/AppAsks`; the library's `apps.ask` and `apps.AskError`
(the envelope, as `ReadError`). **The apps server is also a channel** (dual-role, gate-on-live,
`AddAgentTurns`), dialled as the `apps` endpoint at `sharedServers.apps`'s address with no default agent
(`AgentAppSettingsTests`). What the agent believes and does with an ask: `channels.md` (`AppTurn`).

- **`POST /_ask`** (`AgentAsks`): `{ text, schema?, conversation? }`, strict (`AppAskRequest`, read by hand so
  a refusal names the field and what it must be, never the parser's .NET words: an unknown or twice-named
  field refuses it whole; `Asks:MaxTextLength`; `schema` `{ name, schema }`, name `[A-Za-z0-9_-]{1,64}`,
  schema a JSON object ≤ `Asks:MaxSchemaBytes`, sent as written, never checked for strict mode's rules).
  **Settled exactly as a read** (origin's own page, viewer before app, the one 404 before the body); `no-store`.
- **Images** (`apps.ask(text, { files })`): a `multipart/form-data` of exactly one `ask` field (the same
  JSON) and a `files` part each (`AppAsks.AskField`, `FilesField`). Anything else in the form, more than
  `Asks:MaxImages`, empty or over `Asks:MaxImageBytes`, or **bytes** of no type in `Asks:ImageTypes`
  (`AppAskImages.Sniff`; the page's type is never believed, the sniffed one is sent; the code's default takes none, the shipped file names JPEG, PNG, WebP, GIF) is 400
  `invalid_argument` **before any turn or count**; the body is bounded to the JSON plus the images' bounds.
  Kept only once counted and the conversation settled, in the upload store (`AskUploads`,
  `<volume>/.uploads`, a name no household id takes) **for the app's household under the ask's conversation**, named on `Attachments` in
  order; taken back (`UploadStore.Remove`) when nobody listened; swept after `attachmentRetention`. Handed
  only to a fetch for a turn of that conversation in that household (`mcp-hosting.md`, `AddUploadStore`); a
  follow-up sends none and its history hydrates the first ask's. Nothing checks the model sees images.
- **The message**: `AgentId` from `app.meta.json`; the session's `apps` assertion (renewed if due) or, from a
  check's session, its call token as `CheckCallToken`, never both; label principal `("apps", user id,
  Account)`; `AppTurn` with the origin's own manifest's instructions and `asks` (servers **by configured
  name**: a `sharedServers` key or a household server's own name, never a host and port; shape `TunnelCredentialProtocol.IsServerName`)
  — the served commit's, the preview the tree's; on a shared app those `Within` its approval for every
  viewer, an unapproved server left out, never the ask refused. The page's schema is `ResponseFormat`
  (strict, ADR 0044), the manifest's `model` (`vendor/name` shape) `ConfigPatch.Model`; absent, neither is
  sent; off the agent's `patchableModels` the ask runs on its own model. Sent by `AgentTurns` under its own
  key, waited `Asks:Timeout` (a check's no longer than its session has left); the page leaving or the wait
  ending cancels the turn **naming the agent** (the agent groups by conversation and agent).
- **An ask leaves nothing a later turn acts on** (user's decision, 2026-11-26): a write to a schedule or a
  watch, or a `web_login`, is refused as an asked call whatever the agent's whitelist says, so an app's text
  never runs later as a full turn of the viewer (`channels.md`, the app-turn bullet). Other never-asking
  writes run.
- **A check's ask writes nowhere** (`MockedWrites`, `Domain/Tools/FileSystem`): the conversation group makes one for
  a message admitted on a check's call token alone (`AppTurns.IsChecks`), carried `TurnRunOptions.MockedWrites` →
  `McpAgent`'s chat options (an app turn's only) → each call's own arguments (`ToolApprovalChatClient`, beside
  `ToolPermission`), never ambient. Past every gate the approval client holds a call to (a write a later turn acts
  on still refused first, the whitelist, the exec screen), each file tool call runs under a `WriteMock` of its own
  (`MockedWrites.Carried`, the wrapper every file tool is offered through): the tool runs as ever, every mount it
  resolves seen through the mock's view (the virtual-filesystem rule's "A call may write nowhere"), and a success that
  judged a write answers the tool's own shape with `mocked: true` and is kept as a `MockedCall`. An exec runs one
  bare action (`BareAction.Parse`) judged as a page's run, anything else refused `permission_denied`
  (`MockedBackend.NoBareAction`), and no command reaches a sandbox. Other tools run as for any ask.
  `MockedWritesTests` drives every offered file tool under the mock and fails on one with no case, or one that
  mocked a write with no reading (`AppAskWrite.Of`). Each
  mocked write (`AppAskWrite`: operation, path, `destination`, a run's `args` and `exitCode`; `copy` is an ask's alone) is sent
  beside the reply as its call returns (`AppAsks.MockedWritesData` as a `ReplyContentType.Data` chunk,
  `ConversationGroup.WithMockedWrites`), so a turn that then fails has said them; `AgentTurns` keeps every data chunk on
  `TurnReply.Data`, which `AppAsks.MockedWritesIn` reads.
- **Conversations** (`AskConversations` over `OpenConversations`, keyed by app id and viewer `Account`,
  carrying the building agent): none named opens one; a named one continues only if this app and viewer
  opened it, within `Asks:FollowUpWindow` of its last turn, on the same building agent (the agent's history
  is per conversation and agent). Anything else — unknown, another app's or viewer's (published and preview
  are one app), expired, lost to a restart (**in memory by design**) or to the deployment-wide ceiling
  (`AskConversations.Ceiling`, longest idle goes) — is 410 `conversation_expired` before any turn, checked
  after every other refusal since continuing restarts the window. Each ask carries its own `schema` (a
  follow-up without one is answered in text).
- **The daily cap** (`AskCounts`, `AskCaps`): counted **per app** (every viewer, published and preview one
  count) over a **rolling 24 hours** by the minute sent in, **once nothing else refuses, before the
  conversation is looked at**, under a per-app lock; **given back** if the conversation is refused or
  nobody listened (a conversation it opened forgotten, `OpenConversations.Forget`). Counts at `<app>/asks`,
  durable, gone with the app, never listed, committed or counted toward the quota. **The limit is
  `AskCaps.LimitAsync`'s alone**: the `app-asks` view (`ICallHousehold.AppAsksAsync`, on the viewer's
  assertion; a check's on `call.Household`, carried on `ViewerProof.CheckCall`), kept a minute or until a
  save is heard — the app's cap, else the household's `dailyCap`, else `Asks:DailyCap` (200)
  (`AppAsksSection.LimitOf`). **Never lifted**: refused is 422 `permission_denied` (`CapRefused`), anything
  else unreadable (an unparseable answer included) 503 `transient_dependency` (`CapUnreadable`), before
  counting. Owners set caps on `/admin/apps` (`admin-owner-pages.md`, "Apps"). A check's asks count.
- **`instructions`** (`AppManifest`): a repository-relative `.md` path, judged on every way in; the file is
  read at publish (`./publish` refuses none, a link, empty, not UTF-8, over `AppAsks.MaxInstructionsBytes`)
  and at each ask. The bound is a constant: 16,000 bytes keep `app_instructions` within its 4,000-token
  budget (`AppAsksTests`).
- **Answers**: 200 `{ conversation, text }` or, with a schema, `{ conversation, value }` (the text parsed
  whole, `AppAsks.ReadReply`; never both). Else the envelope: 400 `invalid_argument`; 422 `invalid_argument` (the provider refused the schema: a 400 to a strict-format request, which the agent says as `ResponseFormatRefusedException`, `AppAsks.SchemaRefused`, no retry since it recurs); 422 `invalid_reply`
  (not retryable); 422 `permission_denied` (no instructions; a refusal, its `RefusalAnswers` sentence as the
  message, `RefusalAnswers.Codes.Unchecked` as `transient_dependency`); 422 `transient_dependency` (a failed
  turn, or none answered — an ask ended on refused calls); 410 `conversation_expired`; 429 `quota_exceeded`
  (names the limit, `freesAt` unless the cap is none: `AppAsks.Capped`); 503 nobody polling; 504 `timeout`.
  **On the preview alone**, since published viewers may be any member: an unparsed reply rides as `reply`
  (`InvalidReply`), a failed turn's own words (often a provider's refusal) as `failure` (`Failed`), clipped, and
  what a check's ask mocked as `mockedWrites` (`AppAsks.MockedWritesField`, `AppAskWrite`s in the shape of a
  `CheckWrite`) beside the answer or any envelope a reply came to (200, 422); never on the published origin,
  whatever the agent sent.

## App sign-in

`AppViewers`; wire in `Domain/Apps/AppSignIn`; the accounts side in `accounts.md`, "The app sign-in".

- **A sessionless page** is a 302 to `{PublicBaseUrl}/accounts/app-sign-in` with a fresh state, also set as
  `__Host-app-sign-in`; the origin is the Host with the proxy's `X-Forwarded-Proto`. Empty `PublicBaseUrl`
  sends nobody: the 404.
- **The callback** `/_app/sign-in`: the state must equal the cookie **before the code is redeemed** (a code
  sent to another browser is neither believed nor spent); the code is redeemed **for this origin**
  (`IAppSignIns.RedeemAsync`) and **the verified assertion's claims alone** (`AppChannels.Apps`) name the
  person, household and `sid`; then 303 to `AppSignIn.SamePath(path)`. A refused code is 400 and never
  redirected again; an outage or an unverifiable assertion 503. Cookies are `Secure; HttpOnly; Path=/;
  SameSite=Lax`, no `Domain`.
- **Renewal** after `Sessions:AssertionKept` (at most half the accounts `AssertionLifetime`,
  conformance-checked), via `IAppSignIns.RenewAsync`: nobody, a suspended household, or another person or
  `sid` **ends the session**; an outage or unverifiable answer **is a 503 and ends nothing**.
  `EndedAppSessionsListener` ends every session of a person on `SessionsEnded`.

## The app call API

A built app reads and writes the household as its viewer (wire in `Domain/Apps/AppCalls`; the client
library is `AppOriginFiles.Library`, whose refusal is `apps.ReadError` carrying the envelope).

- **`POST /_vfs/<operation>` on the origin** (`AppPages.ReadAsync`), one JSON object of the tool's arguments
  (≤ 64 KiB), **from a page of that origin alone** (the `Origin` authority is the Host: sibling apps are
  same-site and carry this cookie). Settled as a page is, then forwarded (`AgentCalls`) with **the reads and
  writes of the origin's own manifest** — the served commit's, so a tree edit widens nothing until published, and no
  more than approved while shared — the building agent from `app.meta.json`, and the session's assertion,
  renewed first if due. Answered `no-store`; an agent unreachable or not believing this server is a 503
  `transient_dependency`.
- **The agent's route** `POST /internal/app-calls/<operation>` (`AppCallsApi`, never routed by Caddy)
  believes **the apps server's own credential** (`MCP_SECRET_APPS`; the agent API's secret opens nothing
  here) for the app, and for who reads **the viewer's `apps` assertion** (a person) or, from a check, the
  agent's own call token (`AppCalls.CheckCallTokenHeader`), never both; no other header. Then, per read
  (`AppCallRunner`), the household's standing as a turn's (`HouseholdStanding`: a refusal `permission_denied`,
  unreadable `transient_dependency`), the registry, and `AppRead`. 200 the tool's JSON or the bytes, 422 the
  envelope, 401 not believed — what `AgentCalls` passes on.
- **What is read** (`AppRead`): each operation the file tool's own call (`VfsCall.ToolAsync`), the blob the
  bridge's byte read (`vfsBridge:maxFileBytes`). `permission_denied`: an operation neither in
  `AppCalls.Operations.Reads` nor `.Writes` (`AppRefusals.NoOperation`), a mount point (resolved, else the first segment)
  not in `reads` — **checked per request**, since the cached registry is shared by every app of that agent
  and viewer — and a tool the agent is not offered or whose whitelist would ask (`ViewerRegistry.Offered`,
  `Permission`). A malformed argument is `invalid_argument` (`ToolError.CodeFor`); a read mount missing
  while a household server is offline is `transient_dependency` naming it; an agent the household no longer
  has refuses every read.
- **Writes** (spec `.scratch/app-writes/spec.md`): `AppManifest.Writes`, fs_glob patterns on virtual paths
  (`IsWritePattern`: a slash and a mount's name written out — a slug, so no wildcard — never `/apps`, no
  empty, `.` or `..` segment, no backslash, expandable braces), so an owner reads which mount an app writes
  and an app never changes apps. The wire's operations are `AppCalls.Operations.Reads` and `.Writes`
  (`create`, `edit`, `remove`, `move` by the text create, text edit, remove and move tools' own argument
  names; `run`, `{ path, args }`, `AppCalls.RunArguments`); `/_vfs/<write>` is settled and forwarded exactly
  as a read, `AppCallScope.Writes` the origin's own manifest's (served commit's; the tree's on the preview).
  `AppCallRunner` hands a write to **`AppWrite`** over the same `VfsCall`, standing and registry reused, judged
  in this order, every path before anything runs: arguments (each of the tool's type; `edits` objects of
  string `oldString`/`newString` and flag `replaceAll`; `content` a string, never coerced; `args` strings),
  every path absolute, two segments at least, none empty, `.` or `..` (`**` and a bare mount would cover a
  climb), a run's last a `BareAction.IsName`, else `invalid_argument` naming the argument; **every path**
  (a move's both ends) covered by a pattern **as spelled** (`GlobRegex.CompileMatcher(…, ignoreCase:
  false)`: a grant names paths, a disk is case-sensitive) or a bare mount point's subtree, else
  `permission_denied` naming the uncovered one; an unmounted mount while a household server is offline
  `transient_dependency`; the check (below); then the call. **A covered directory goes whole**: a remove or
  move of `/notes/lists` takes what lies under it, which the pattern alone might not match (a timer's
  cancel is its directory's remove). A file write is **the tool's own call** (`VfsCall.ToolAsync`, every
  path gated on served and on the tool offered and unasked, a move's destination as much as its source),
  answered with the tool's own result or envelope; a run is **`VfsCall.ActionAsync`**: one bare action of
  exactly those words (`BareAction.Render`) on the action's directory, gated on `exec` offered and unasked,
  never a command line or a sandbox, 200 `{ stdout, stderr, exitCode }` — a failing action is its own
  answer, not an envelope. **A page's write may leave a later turn** (user's decision, 2026-11-28): its
  caller is no turn's (`ConversationContext.OutsideATurnOf`, `ViewerRegistry.CallerFor`), so a schedule or
  watch it writes is signed a delegation as the viewer and fires as them, and one naming no delivery names
  none (`AnswersAt`), its fire going to `Domain/delivery.json`'s default, never the `apps` channel; an
  ask's call still leaves none (`delegations.md`, `DelegatedWrites.MayBeLeftBy`). `/schedules/jonas/**`
  covers a schedule's create (at its directory or its `schedule.json`), edit and remove. **A check's write is a validated no-op**
  (`ViewerRegistry.Call(…, writesNowhere)`, from the verified call token alone — nothing forwarded beside it, argument
  or header, turns it on or off; an assertion's write, the author's preview included, is always real): the same
  `AppWrite`, the same gate on **that write's tool alone** and the same tool call or action call, on a `VfsCall` whose
  every mount is seen through its `WriteMock` (the virtual-filesystem rule's "A call may write nowhere"), so nothing
  is signed or delegated. Refused, it is the envelope a real write gets; judged, the tool's success shape on the
  caller's paths with `mocked: true` (`VfsCall.Answered`; a run `{ stdout: "", stderr: "", exitCode: 0, mocked: true }`, or of
  an action not there exit `BareAction.NotFoundExit` with `BareAction.NotFound`'s stderr, as the catalogs answer one). The library's `apps.create(filePath, content, options)`, `apps.edit(filePath, edits)`,
  `apps.remove(path)`, `apps.move(sourcePath, destinationPath, options)` and `apps.run(path, args = [])`
  throw `apps.ReadError` (with `operation`; a move's `path` its source), reported to `/_errors` as kind
  `write` ("Runtime errors"); in a check they are kept on `apps.writes` ("Checks").
- **The write rate** (`Writes:PerSessionPerMinute`, the apps server's appsettings alone, 30): a page's
  writes are counted per app session (`SessionMinutes`, keyed on its cookie; a check's session counts
  too), after it is settled and before its body is read or anything forwarded; past it 429
  `quota_exceeded` naming the limit and its value (`AppCalls.WritesCapped`), `no-store`, until the
  session's minute is out. Reads are never counted, and `/_errors` keeps a count of its own.
- **The cache** (`ViewerRegistryCache`): one registry per (household, agent, person), single-flight, leased
  per read; a stale one (`IsStaleAsync`) is rebuilt, one idle `appCalls:registryIdle` let go, an evicted one
  disposed when its last lease ends, a failed build never kept.
- **Wiring** (`AGENTURL`, the credential pair, the route off the proxy) is conformance-checked.

## Checks

`./check` (`AppChecks`) opens the preview in a headless Chromium of its own as the turn's person, in the
`apps-browser` container, never in `mcp-apps` (whose image has the Playwright driver alone).

- **`--only <file>.js`** (repeatable, `checks/` optional) runs those assertion files alone, a name no file
  has exit 2 naming those there are; a viewport whose assertions ran is shot again after them
  (`<W>x<H>-after.png`, `screenshotAfter`). A build moved files out of `checks/` and back to run one, and
  never saw the page an assertion drove to.
- **What went wrong is in its output** (`AppActions.CheckSummary`): per viewport, the counts, then failed
  assertions, console errors (each led by where it came from, the preview's own by path: Chromium names a failed
  load's address nowhere else), failed requests, policy violations, refused reads, failed asks, refused writes, and
  mocked writes last (so the cap cuts those first), a line each (first line, clipped, capped); a viewport that saw
  exactly what an earlier one saw names it instead. The agent reads
  `report.json` for the rest, never to learn what failed.
- **A refused read is not a failure**: a `/_vfs/*` read on the preview answered 422 (the tools' envelope)
  is a `refusedReads` entry (operation, path, code, message), and Chromium's console line for that address
  is dropped, since the page may well have shown it as it should. Any other answer of 400 or worse there
  (no session, nobody answering) stays a failed request.
- **Nor is a write** (`AppChecks.ReadWrite`, read off the network, never the library): every POST to
  `/_vfs/<write>` on the preview is a `writes` entry (`CheckWrite`: operation, `path` — a move's source, `destination` its other
  end — a run's `args` and answered `exitCode`, never content or edits), in the order answered: under 400 `mocked: true` where the
  answer says so; 400 to 499 with the tools' envelope (422, the rate's 429) refused, `errorCode` and `message`,
  its console line dropped; anything else (no session's 404, a 5xx) stays a failed request. Summary lines
  `mocked write: <operation> <path> [words] [(exit <n>)]` (words as `BareAction.Quote` spells them, the exit only
  where it is not 0) and
  `refused write: <code>: <message>`; neither changes the exit code.
- **`apps.writes`** is the same entries (a run's `exitCode` included), kept by the library in the page as answered (a refused one 400 to 499
  with the envelope alone), a frozen copy per read, and **empty outside a check**: a check's session alone is
  served `AppOriginFiles.CheckLibrary`/`CheckModule` (`AppPages.GeneratedAsync` on
  `ViewerProof.CheckCall`), so nothing the page sends or sets turns it on. It is no named export of the module
  (an export would be what it held at load).
- **Nor is a failed ask**: a `/_ask` on the preview answered 400 or worse **with the tools' envelope** (any
  status: 400, 410, 422, 429, 503, 504) is a `failedAsks` entry (status, the ask's `text` when sent as JSON,
  code, message, hint, and the preview's `reply` or `failure`), its console line dropped, a summary line
  `failed ask: <code>: <message>` with what the agent said or the reply beside it; an envelope naming no
  code is `internal_error`, as the taxonomy reads one (`AppChecks.ReadFailedAsk`); an answer that is no
  envelope (the origin's 404, fields that are not strings) stays a failed request. Neither changes the exit code.
- **An ask's writes are listed under it**: every POST `/_ask` on the preview, whatever its status, whose answer
  names `mockedWrites` is an `askWrites` entry (`CheckAskWrites`: status, the ask's `text`, its `writes` as
  `CheckWrite`s, mocked; `AppChecks.ReadAskWrites`), apart from the page's own `writes` and from `apps.writes`.
  The counts line says `<n> mocked by asks`; each is a `mocked write: <operation> <path> [words] (by the ask:
  <text>)` line after the page's mocked writes. Neither changes the exit code.
- **A check's asks are real turns** (`AppTurnAgentTests`, `AppsAsksTests`): the page asks as the check's
  person on its call token, against the tree's manifest and instructions, counted toward the app's cap,
  each waited on no longer than the check has left (`Checks:Settle` and every viewport reloading the page
  mean an ask made on load is made once per viewport).

- **It reads and asks as the call's own token** (`FileSystemCaller.CallToken`; `CallHouseholdConformanceTests` keeps
  every other reader out), on an app session of its own (`AppSessions.OpenCheck`, with the call's
  `call.Household` for its asks' cap; a call proving no household runs no check): the preview only, never
  renewed, ended with the check. The agent believes the token as **its own signature for the apps server,
  naming a person** (`CheckCallVerifier`: its `SigningKeyStore`, audience
  `TokenAudiences.CallTo(sharedServers.apps)`; the guest, nobody, another server's, or both headers are
  401 for a read; for an ask, both together, or any of those, is refused `not-verified`,
  `person-assertions.md`, "The one exception"). Nothing is minted, so `Checks:Deadline` (5 min, user 2026-11-27: a game's checks ran past 30 s) is at most the agent's `callTokens:refreshMargin`
  (`DeploymentConformanceTests`).
- **The browser** (`CheckBrowser`): full Chromium (the headless shell ignores the secure-origin flag), **one
  per check**, **always in Chromium's sandbox** — no `--no-sandbox` fallback; a host that cannot sandbox
  fails the check — with app origins mapped to the pages listener by a host-resolver rule, never DNS. An
  empty `Checks:Browser:Endpoint` launches it here; set, it connects to the Playwright server.
- **`apps-browser`** (`DeploymentConformanceTests` pins it): `run-server --unsafe` (without it the server
  drops `args` and `chromiumSandbox`) on **port 10080, a Chromium-restricted port**, so no page can dial the
  launcher; **no secret, setting, volume, port or capability**, read-only; on a network with `mcp-apps`
  alone, **`internal: true`** — no route to the LAN, the host or the internet, nothing shared with Redis,
  the agent or accounts. Its seccomp profile is Docker's default plus namespace `clone`/`unshare` and
  `chroot`; a host refusing a user namespace is fixed on the host, never with `--no-sandbox`.
- **The egress proxy is the browser's one way out** (`CheckEgress`): **CONNECT only**, the target resolved
  **once** and refused unless **every** address is public (`EgressAddresses.IsPublic`, default deny), then
  **dialled at a judged address, never the name again** (no DNS rebinding); a redirect's hop is a new
  CONNECT. A raw listener (`Listeners.Egress`) outside the MCP gate and the pages listener, bound on
  `mcp-apps`'s address facing the browser server, so no other container gets out through it. The bypass list
  sends app origins direct and loopback through the proxy (the later rule wins, so a `.localhost` apps
  domain still goes direct).
- **What the page reaches**: a context route lets through the preview's origin, `Cdns` and the tree's
  `connect` alone (else `blocked`), and **nothing is kept of a page that is not the preview** — screenshot,
  snapshot, console and assertions only while the main frame is on it. The policy is never bypassed.
  Assertion files (`checks/*.js`) are read here as text and evaluated in the page, so nothing of the app
  runs outside the page.
- **Output** goes under `BuiltAppStore.ChecksDirectory` (never committed, served or counted), swapped in
  whole as `latest/`, shown read-only at `/<slug>/.checks/latest/`. **A check past a concurrency limit
  (`PerHousehold` 3, `Total` 6) waits for a slot** (user, 2026-11-27: two builders in one household refused
  each other), within its deadline, which runs from the ask; only a wait that outlasts it is refused
  `permission_denied` naming the limit, and the summary says how long it waited. The deadline closes the
  browser; the summary names a viewport cut short (how many assertions ran), those never opened and an
  icon not drawn. Piped in a sandbox command, `./check` is a bridged action: `ACTION_WITHIN`
  (`sandbox-runtime/src/vfs/http.rs`) outlasts the deadline (`DeploymentConformanceTests`).

## Runtime errors

What a page met in somebody's browser (wire in `Domain/Apps/AppErrors`), for the agent to read.

- **The client library reports** uncaught errors, rejections, failed reads, failed writes and failed asks to
  `POST /_errors`; a thrown value that is no Error is named by its type alone, so what the app held never
  leaves the page. A failed ask (kind `ask`, `AppErrorAsk`) carries its envelope's code, message and hint
  alone — **never the ask's text, schema, images or a `reply`/`failure` riding on the envelope** (the strict
  shape refuses them). A failed write (kind `write`, `AppErrorWrite`: any of `Operations.Writes`, a 429
  included) carries its operation, path, a move's `destination` (for a move alone) and the envelope —
  **never its content, edits or words**.
- **`POST /_errors`** (`AppErrorReports`): from a page of that origin alone, settled as a read (the one
  404). **The body is the page's word only for what went wrong**, parsed strictly (`AppErrorReport.Parse`);
  **the server stamps the rest** (time, user agent, viewer, origin, `retryable` from this side's taxonomy);
  `Errors:PerSessionPerMinute`, then 429.
- **Only the author's own report keeps the page's text.** A member's is **reduced** (`AppErrorReduction`):
  kind, a standard error name, frames and route only where they name a file the origin serves (in the
  origin's own spelling), a read's operation, mount point (only one the manifest reads) and code, a write's
  operation, each end's mount point (only one a granted write pattern's first segment names:
  `AppErrorReduction.Write` over the served manifest's writes, so nothing while a shared app's approval
  names none) and code, an ask's or a write's code alone (no error type), and `reduced`
  (`AppErrorReduction.Note`). No message, stack, user agent or hint: a bounded numeric channel, so
  an error carries nothing past the approved reach.
- **Kept** at `<app>/errors` (`AppErrorLog`: newest first, the newest `Errors:Kept`, written unescaped since
  it is never served; never committed or counted; a deleted app's report is dropped), shown read-only at
  `/<slug>/errors`.
- **The operator sees** an `AppRuntimeError` `ErrorEvent` under **the app's own household** — a member's
  without their text. **A check's report is answered 204 and kept nowhere** (`report.json` already shows
  it).
