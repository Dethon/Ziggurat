---
paths:
  - "McpServerApps/**"
  - "Domain/Apps/**"
  - "WebChat.Client/wwwroot/push-handler.js"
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
  `errors`, `asks`, `choices`, `notified`, `state`) is laid out on `BuiltAppStore`. Each list in it but `errors`
  (`AppErrorLog`) is read and rewritten whole by `KeptList`, which never makes a deleted app's directory again; a deleted app leaves a `.removed/<id>` tombstone, and asks'
  images wait in `.uploads/` beside the households.
- **Ids** (`BuiltAppId`): cryptographic, unique across households; the repository and the link
  (`<slug>-<id>[-preview].<AppsDomain>`) are named by id, so a rename keeps links. `AppsDomain` (compose
  `x-apps-domain`, shared by `mcp-apps` and `caddy`) is never under the session cookie's domain. A quota
  refusal names the limit and its value.
- **The `apps` skill** (`Domain/Prompts/Skills/apps.md`) is served by this server, so it reaches exactly the
  agents offered `/apps`; `AppsSkillTests` holds every name it teaches to the code — every manifest field,
  library export (and an assertion's `apps.writes()`, `AppChecks.WritesMember`), `apps.ask` option and answer key, every code `AppAsks` spells,
  a malformed ask's and the library's own (not the deleted-app race's `not_found`), every call's arguments
  (`AppCalls.Arguments`), a run's answer, the schedules and watches patterns it teaches, `AppWriteEntry`'s and
  `CheckAskWrites`' fields, the summary lines and every errors kind — and every limit it states to the shipped
  settings, so changing a limit changes the sentence. It never names the preview's `mockedWrites` (no page reads it).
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
- **Who opens what, and what of it they are granted, is one judgment** (`AppAccess`, of a person and their proof,
  with no request; `AppPages.SettleAsync` asks it for pages, reads, writes, asks and reports alike, and
  `ApprovalReading` says when an author was let in on an approval not read): the published origin to its author and, while an app space, every member of its
  household; the preview to its author alone. **The viewer is settled before the app is looked up**, so a
  sessionless page goes to sign in whether or not the app exists. Anyone who may not open it, an unknown
  label, a non-GET (but the `/_vfs/*`, `/_ask`, `/_notifications/*`, `/_settings/*` and `/_errors` POSTs), an unpublished app: **one 404, byte for byte**,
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
  `<head>`, the manifest link `crossorigin="use-credentials"` since the manifest is behind the session, and
  an icon link to `/_app/icon.svg`, so no `/favicon.ico` is asked for (a check saw its 404 by timing).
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
  The preview is network first. `/_vfs/`, `/_ask`, `/_notifications/`, `/_settings/`, `/_errors`, `/_app/sign-in` and `/_app/sw.js` are never cached.
  Residual: a shell opened offline after a narrowing runs the old policy until it is back online.
- **A deleted app's origin**: navigations a 410, `/_app/sw.js` a worker that clears, unregisters and
  reloads. Its id stays taken (`BuiltAppStore.IdTaken`), so no later app inherits its storage.

## App spaces

An **app space** is a household space sharing a published app (`HouseholdSpace.AppId`; owners' side in
`admin-owner-pages.md`, the hub's in `chat-hub.md`).

- **The household's `spaces` section is the one truth**; the apps server keeps no copy. `mcp-apps` may read
  that view, `app-asks`, `apps-feature` and `agent-names` alone (`InternalCallers`), on the call token for the mount and on **the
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
  served manifest's reach `Within` it (`AppAccess` narrows once, for both policies, the reads,
  the writes and an ask's servers); a read or write `Beyond` it is `permission_denied` naming an owner's
  approval. **Every entry is covered only by the same string**: an approved write pattern covers that
  pattern as written, never a broader or narrower one (`/ha/light.kitchen/turn_on` approves no
  `/ha/light.*/turn_on`), and `Problems` judges approved patterns by `AppManifest.IsWritePattern`. No approval grants nothing. **Accounts never closes an
  author's own app**: spaces unreadable or refused open it under its whole manifest (their own data only)
  **but for its writes**: an approval not read grants none (`Access.Open.WritesWithheld`), each write answered 503
  `transient_dependency` (unreadable) or 422 `permission_denied` (refused) and never forwarded. The preview reads no
  spaces and writes under the tree's manifest.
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
- **A check's ask writes nowhere** (`MockedWrites`): made by the conversation group for a message admitted on a
  check's call token alone (`AppTurns.IsChecks`), carried on the turn's run options (an app turn's only) and then on each
  call's own arguments (`ToolApprovalChatClient`), never ambient. Past every gate of the approval client, each file tool call
  runs under a `WriteMock` of its own (`MockedWrites.Carried`; what it judges: `virtual-filesystem.md`, "A call may
  write nowhere"); an exec runs one bare action or is refused `permission_denied` (`MockedBackend.NoBareAction`),
  never in a sandbox. Each mocked write (`AppWriteEntry.Of`; `copy` is an ask's alone) is said as its call returns,
  a `ReplyContentType.Data` chunk (`AppAsks.MockedWritesData`, read back by `AppAsks.MockedWritesIn`;
  `mcp-hosting.md`), so a turn that then fails has said them. `MockedWritesTests` fails on an offered file tool
  with no case, or one that mocked a write with no reading.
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
  what a check's ask mocked as `mockedWrites` (`AppAsks.MockedWritesField`, `AppWriteEntry`s) beside the answer
  or any envelope a reply came to (200, 422); never on the published origin, whatever the agent sent.

## Notifications

Spec `.scratch/app-notifications/spec.md`; wire `Domain/Apps/AppNotifications`; the library's `apps.notify`,
`apps.notifications` and `apps.NotificationError` (the envelope, as `AskError`).

- **The recipient is the viewer who asked, always, on their own WebChat devices**: no operation names a person,
  device, address or key, and none lists one. **An app never says where a push goes** (user's decision,
  2026-11-30): its page's code is its author's, so a subscription it handed over could be the author's, and
  would be pushed what the app reads as its viewer.
- **The button in the app is the consent** (user's decision, 2026-11-30): `AppReach` has no field for it, scripts
  published later need no new one, and the app's code can turn it on with no tap. That is accepted because it
  reaches nobody but the viewer; a change that lets it reach anybody else ends that.
- **An app's code cannot add a WebChat device as its viewer**, which all of this rests on: the apps domain is
  outside the session cookie's (`DeploymentConformanceTests`), that cookie is `SameSite=Lax`
  (`PasskeyCeremoniesTests`), and the page's policy connects to its own origin and its granted ones alone. The
  hub checks no `Origin`, so keep the first two.
- **`POST /_notifications/<operation>`** (`status`, `enable`, `disable`, `notify`; `NotificationRequests`), strict
  bodies, all but `notify`'s `{}`, settled exactly as a read. The first three answer one of
  `AppNotifications.Statuses`; `webchat` is WebChat's on on none of their devices, where `enable` keeps nothing.
  `GET /_app/webchat` (`apps.notifications.webChat`) redirects a viewer to WebChat, which asks the browser as it
  opens. They are the published origin's alone: on the preview `status` answers `unavailable` and the rest
  `unsupported_operation`, before anything is judged or kept (the link to WebChat works there too). A check's page is answered as a published one's, mocked ("Checks").
- **The choice and the devices are two things.** `NotificationChoices` (`<app>/choices`) keeps who turned an app's
  on. It ends only by turning it off, losing the app (`AccessOver`, `AccessEndings`) or the app's deletion. `WebChatDevices` reads where they are told
  from WebChat's store (`IPushSubscriptionStore.GetByPersonAsync`), whatever space each was added from; one with
  no session recorded is not told. No devices, or a store that cannot be read, ends no choice, and unreadable is
  not none. **The store is WebChat's**: the apps server adds nothing, and removes a device only by WebChat's
  rules (its session is over, or its push service says 410), only as its person's and as it was judged (`RemoveUnchangedAsync`), never for an app's reasons.
- **`AppStandings` is the one judgment of whether anything may be done now for a person with no page open**
  (each send, per device's session, after it is asked for): `SessionRenewals`, then `AppAccess` on that assertion
  with its approval `Settled` (an unread one is not now, the author's included), then the household's `apps`
  feature (the `apps-feature` view; pages do not ask it). **Only what has ended ends anything**:
  `SessionOver` (ended, or naming somebody else) that session's devices, and `AccessOver`
  (`AppOpening.Closed.Ended`: removed, unshared, another household's) their choice. **Anything else
  is `NotNow`** and ends nothing: an outage, a suspension, the feature off or unreadable, a read refused, and
  an app serving nothing just now (a rolled-back server may not read its manifest). Once a send is judged, the choice
  and the devices are read again (`AppNotifier`): what went or changed meanwhile is not told.
- **Limits** (`AppNotificationSettings`, the apps server's appsettings alone): a page's
  `PerSessionPerMinute` (429 `rate_limited`, before its body is read), and `PerViewerPerDay` for one person and
  app over 24 hours from whatever notifies (429 `quota_exceeded`, with `freesAt`; `NotificationCounts`,
  `<app>/notified`, apart from the choices so turning them off and on lifts nothing). Counted once there is
  somebody to tell, so a refused one costs nothing and one no push service took still counts. `RollingDay` is
  the day asks and notifications both count in.
- **Once any push has begun, what they came to is always said** (`AppNotifier`): each device's has a time of its own
  (`Notifications:PushTimeout` for a page; `Background:PushTimeout`, well under `CallTimeout`, for a script), and one out of it, or cut off with
  the call, counts as not taken, though a push service may have taken it and answered late. A script not
  told that it had told somebody keeps no state, and would tell them the same at every run.
- **A push endpoint is still somebody's word**, posted to WebChat's hub: the apps server dials it through
  `PublicDialler` alone.
- **What is shown is the server's to say** (`AppNotification.Pushed`): the title starts with `AppNotification.Label` and
  then the app's name with nothing hidden in it, so **no app passes for WebChat whatever it is called**: a name is its
  author's word, neither unique nor approved, so it never comes first and never proves which app it is; the tag is `app:<id>:<tag>`, so it replaces
  nothing of WebChat's or another app's; `url` is this app's address and its `path`, **from the
  app's root however it was written** (`./`, `today`), judged once rooted and sent as it was judged (`AppNotification.OwnPath`). WebChat's worker (`push-handler.js`) shows one with `app`, with WebChat's icon,
  whatever is on screen, and a tap opens a window rather than moving WebChat's. **An older worker reads only
  `title`, `body` and `url`, so keep them**. The bounds keep it within a push's one 4,096-byte record.
- **Nothing of a notification or an endpoint is logged**, so a push failure's exception, whose words hold both,
  never is. A refused one is an errors entry of kind `notify` (`AppErrorNotify`: the envelope alone; a member's,
  its code).

## A viewer's settings

What each person picks in an app, for them alone (user's decision, 2026-12-01): `apps.settings.get` and `set` in its page,
`get` alone in its background script. Wire `Domain/Apps/AppViewerSettings`.

- **`POST /_settings/get`** takes `{}` and **`/_settings/set`** the JSON value alone (`null` forgets it), settled exactly as
  a read (`AppPages.ViewersOwnAsync`, which notifications share) and answered here (`ViewerSettingsRequests`), never by the
  agent. No operation names whose, and nothing of them is logged. They are no write of the household, so they need no
  `writes` and no approval: they reach nobody but the viewer, and a change that lets anybody else read them ends that.
- **`ViewerSettingsStore`** (`<app>/settings`) keeps one JSON value for each person and app, with one more for the author's
  **preview**, so a draft never changes what the published app and its script go by. Nobody else is shown one, the author
  included. `KeptJson` is the one judgment of what may be kept, a script's state included. Limits:
  `ViewerSettings:MaxBytes` and `:PerSessionPerMinute` (saves alone, judged before the body is read). The last save wins.
- **They are no part of the app's notifications, so turning those off keeps them**; never forget them in
  `NotificationChoices`. They go with the app, by a `null`, and when the person is **found** to have lost it
  (`AccessEndings`, which every `AccessOver` goes through, and which ends their choice last). Only somebody with
  notifications on is looked for, so anybody else's stay, read by nobody, until the app goes or is theirs again.
- **A check keeps nothing**: its page's are its viewport's own (`CheckWrites`), judged as real ones and listed nowhere (a
  refused save is a failed request in its report). Each viewport and both script runs start from the tree's
  `checks/settings.json` (`AppActions.SettingsFile`), else null; one no page could have saved stops the check.

## Background scripts

An app's `background` (`AppBackground`: `script`, a repository `.js`; `everyMinutes`, 5 to 1440), judged with the
manifest on every way in, its file at publish and at each run (`AppBackground.ReadScript`). **An older server
refuses a manifest naming it**, so after a rollback such an app serves nothing until the server moves forward.
It runs only with `Background:Runner` (compose) **and** push keys; a page's notifications need no runner. Both
need the keys and WebChat's store (`AppNotifier.Available`, on Redis).

- **Whoever runs a script holds a turn with the runner** (`RunnerTurns`): a check's go ahead of the timer's that
  are waiting, and a held turn is never taken. The poller picks its next run once it has one.
- **`BackgroundPoller` works through due runs one at a time, and households share the runner's time, not its turns**
  (`WaitingRuns`; user's decision, 2026-12-01): the next run is the household's that has used the least of it, by
  turns where they have used the same, and its longest waiting. So a slow script mostly delays its own. One
  with nothing waiting saves nothing up and owes at most what its last run took, and all are level once a look
  (`LookAsync`, then `Looked`) finds nothing waiting: never sooner, since what came due during the last run waited for it. It costs what the poller held the runner for, judging included; a
  check's runs go first and cost nobody. There is one run for each app and person with its notifications on
  (`NotificationChoices.PeopleAsync`). It looks for what has come due again before each run, so a
  household not seen before goes after at most one more of another's. Each waits once, and is judged when it starts.
- **A script that keeps running out of time is run less often** (`RunPaces`; user's decision, 2026-12-01), for that app
  and person alone: from the second `deadline` in a row the wait doubles, to a day (the longest interval there is),
  at times of its own still. **One that `Stalled` counts for nothing**: an outage must not leave alerts slow once it is over. `done` clears it and another served commit starts afresh; any other end changes nothing. In memory,
  as the times are. **A run none of which ran
  (`ScriptEnd.NeverRan`: the runner busy, away or unable to start it) stays waiting**, tried again at the next poll;
  one that starts later than its whole interval is logged with the app's id alone. **When one is due is worked out, never kept**: each app and person has a
  fixed place in the interval (`NextAfter`), so runs are spread, still are after a restart, and missed times are
  not made up. Someone first seen is planned from the last poll (`_looked`), or a time of theirs just gone by would
  cost them an interval. A run that fails changes no time, and one household's or app's unreadable files stop
  nobody else's runs and forget none of its own times.
- **Each timer run that ran publishes one `BackgroundRunEvent`** under the app's household (the dashboard's Background
  page): its app, how it ended, how long it held the runner and how late it began. **Never whose run it was, nor
  anything it read, said or told.** One judged to be none, one none of which ran, and a check's publish none. A run
  whose state or failure could not be kept was one all the same: it paces its script and is published.
- **`BackgroundRuns` judges a run as it starts, on nothing kept** (`AppStandings`, on whichever session of
  the person's WebChat devices stands, so with no device there is no run; what has ended goes as for a send, and
  anything else is skipped, the author's included), then runs
  **the served commit's** script under the manifest as that person is granted it. The tree and the preview never
  run on the timer, and a script published later needs no new consent (user's decision, 2026-11-30).
- **A run's calls are answered in one place, `BackgroundCalls`, the timer's and a check's alike**, for the run's
  person whatever the script says (`ScriptCaller` is all that differs: proof, files, state, whom it tells): the page's reads
  (`AgentCalls`, `Writes` always empty), `notify` to that same person (`AppNotifier`, which judges again and
  counts their day), `fetch`, its state and its person's settings, only read. Any other name is `permission_denied`: **a background script changes nothing**. A read's
  answer is at most `Background:MaxAnswerBytes` (a blob's before its base64); the others have bounds of their own.
- **`apps.fetch` (`ScriptFetches`)** is a GET of one https address and nothing else the script chose, of an origin
  in the manifest's `connect` as narrowed to the approval, compared as origins (scheme, host, port). **Every hop is
  judged before it is asked for**, the address given and each redirect (`MaxRedirects`) alike: https, no
  credentials, granted; then `PublicDialler` judges what it resolves to. Text, JSON and XML alone, at most
  `MaxFetchBytes` **as decoded**, the redirects and the whole answer within the call's own time. Its client is its own,
  never an `IHttpClientFactory`'s, whose logs name each address: **nothing fetched, nor any address, is logged**.
  Tests replace the handler only to trust their own authority, so `AsShipped_…` holds the real registration.
- **A script has no assistant** (user's decision, 2026-12-01: "a notification must always be triggered by something
  deterministic, not an ai turn"): no `apps.ask`, and the call is refused as any unknown one is. Never give it one
  back, nor anything else that lets a model's reply decide what is told. A page keeps `apps.ask`, and its code
  can't be held to that, so the skill teaches it.
- **What a script remembers** (`apps.state`, `BackgroundStates`, `<app>/state`) is one JSON value for each person
  and app (`Background:MaxStateBytes`), shown to nobody, the author included. **It is the script's alone**: a page has
  no `apps.state`, and what its viewer picks reaches the script as `apps.settings` ("A viewer's settings").
  **It is kept only when the run ends
  `done`**; until then what was set is that run's own (`RunState`). **The choice's end takes
  it, and losing every device does not**: every change of choices passes `NotificationChoices.ChangeAsync`, which
  forgets whoever it drops before and after it writes, and ends what a run under way holds, so that run brings nothing back, on again
  meanwhile or not. A run opens its state **before** its person is judged; keep that order.
- **`ScriptRunner`: the connection is the run.** Only the script, its time and its calls' answers are sent: no
  assertion, session, endpoint, address, or id of the person, household or app
  (`NothingThatOpensAnything_OrSaysWhoseRunItIs_ReachesTheRunner`). It reads messages strictly, refuses
  calls past `Background:MaxCalls`, and holds the time itself too (dialling 10 s; a run `Deadline` and 15 s more),
  so a runner that stops answering costs its own run alone. **A run has `Background:Deadline`, 5 s (user's decision, 2026-12-01), its waits included, and each call
  `Background:CallTimeout`, 3 s**, then `timeout`: kept well under the run's, so that where what it asked has stopped
  answering (a read alone may wait 30 s) the script can handle it. **A call's time is from when the script made it**, its
  wait for one of the `CallsAtOnce` included, so however many it makes together, each is refused in time. `ScriptEnd` says how long the script ran (the
  launcher's `ms`, so a slow start is not its own), what it was `Waiting` on, and whether it `Stalled`: a call that was
  asked (never one still waiting behind the script's own) went unanswered for half of `CallTimeout` or more, until
  its own time or the run's ended, or a device's push took all of its time (`ScriptAnswer.Stalled`). Calls merely slow to answer are the script's to pay for. A call that fails here, or whose answer cannot be sent,
  is refused `internal_error`, never left unanswered; one still going as the script ends is cancelled. **JSON may
  spell half of a character** (a string cut through an emoji), which reading as text throws, so it is found in the
  raw message first (`HalfCharacters`): a call with one is refused `invalid_argument`, and so is what `state.set`
  takes; elsewhere it becomes `U+FFFD`. A run's error and console never reach a log.
- **A failed run is an errors entry of kind `background`** (`BackgroundErrors`, `AppErrorBackground`: how it ended and
  the commit), which no page may post (`AppErrors.Kinds.Reported`). A skipped run, or one none of which ran, is no
  failure. The author's keeps its words, its stack in their own file's lines (`ScriptStack`: V8 counts two lines of
  its function and one of the library first, **measured on the real image, so rerun its tests after a Deno or
  library change**). Another member's keeps how it ended, a standard name, and places the served script really
  has; nobody's console is kept. How a run ended is the launcher's own words alone (`ScriptEnd.Said`). **A stack is
  cut before any pattern reads it** (`MaxRead`): whole, one made to be slow held every run up for most of a minute.
  The same failure (how, name, line) is kept once a day for each commit and person, in memory.
- **`apps` in a script is `ScriptLibrary`, its reads and their errors the page's own text** (`AppLibrary`; what a page
  has no form of throws `apps.CallError`), on one line
  so the script starts on the second. No comment may be put in either. It refuses a call whose arguments pass
  `MaxArguments`, since a line past the launcher's `MAX_LINE` ends the run (held together by
  `DeploymentConformanceTests`).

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
- **Renewal** (`SessionRenewals`, the one check of whether a session still stands for a person, with or without a
  page: the fresh assertion, verified and naming the same person and `sid`) after `Sessions:AssertionKept` (at most half the accounts `AssertionLifetime`,
  conformance-checked), via `IAppSignIns.RenewAsync`: nobody, a suspended household, or another person or
  `sid` **ends the session**; an outage or unverifiable answer **is a 503 and ends nothing**.
  `EndedAppSessionsListener` ends every session of a person on `SessionsEnded`.

## The app call API

A built app reads and writes the household as its viewer (wire in `Domain/Apps/AppCalls`; the client
library is `AppOriginFiles.Library`, whose refusal is `apps.ReadError` carrying the envelope).

- **`POST /_vfs/<operation>` on the origin** (`AppPages.CallAsync`), one JSON object of the tool's arguments
  (≤ `AppCalls.MaxArgumentBytes`), **from a page of that origin alone** (the `Origin` authority is the Host: sibling apps are
  same-site and carry this cookie). Settled as a page is, then forwarded (`AgentCalls`) with **the reads and
  writes of the origin's own manifest** — the served commit's, so a tree edit widens nothing until published, and no
  more than approved while shared — the building agent from `app.meta.json`, and the session's assertion,
  renewed first if due. Answered `no-store`; an agent unreachable or not believing this server is a 503
  `transient_dependency`.
- **The agent's route** `POST /internal/app-calls/<operation>` (`AppCallsApi`, never routed by Caddy)
  believes **the apps server's own credential** (`MCP_SECRET_APPS`; the agent API's secret opens nothing
  here) for the app, and for who reads **the viewer's `apps` assertion** (a person) or, from a check, the
  agent's own call token (`AppCalls.CheckCallTokenHeader`), never both; no other header. Then, per call
  (`AppCallRunner`), the household's standing as a turn's (`HouseholdStanding`: a refusal `permission_denied`,
  unreadable `transient_dependency`), the registry, and `AppRead` or `AppWrite`. 200 the tool's JSON or the bytes, 422 the
  envelope, 401 not believed — what `AgentCalls` passes on.
- **What is read** (`AppRead`): each operation the file tool's own call (`VfsCall.ToolAsync`), the blob the
  bridge's byte read (`vfsBridge:maxFileBytes`). `permission_denied`: an operation neither
  `AppCalls.Operations.IsRead` nor `IsWrite` (`AppRefusals.NoOperation`), a mount point (resolved, else the first segment)
  not in `reads` — **checked per request**, since the cached registry is shared by every app of that agent
  and viewer — and a tool the agent is not offered or whose whitelist would ask (`ViewerRegistry.Offered`,
  `Permission`). A malformed argument is `invalid_argument` (`ToolError.CodeFor`); a read mount missing
  while a household server is offline is `transient_dependency` naming it; an agent the household no longer
  has refuses every read.
- **Writes** (spec `.scratch/app-writes/spec.md`): `AppManifest.Writes` are fs_glob patterns on virtual paths
  (`IsWritePattern`: a mount's name written out, never `/apps`; no empty, `.` or `..` segment, no backslash;
  braces expand), so
  an owner reads which mount an app writes. The operations are `AppCalls.Operations.Writes` (`create`, `edit`,
  `remove`, `move` by their tools' own arguments; `run`, `{ path, args }`), the arguments `AppCalls.Arguments`,
  a write's paths those `AppCalls.WriteTargets` names; settled and forwarded exactly as a read, with
  `AppCallScope.Writes` the origin's own manifest's (served commit's; the tree's on the preview).
- **`AppWrite` judges every path before anything runs**, in order: arguments (the tool's types, never coerced)
  and paths (absolute, two segments at least, none empty, `.` or `..`, since `**` would cover a climb; a run's
  last a `BareAction.IsName`), else `invalid_argument` naming the argument; every path (a move's both ends)
  covered by a pattern **as spelled** (`GlobRegex.CompileMatcher(…, ignoreCase: false)`) or a bare mount point's
  subtree, else `permission_denied` naming it; an unmounted mount while a household server is offline
  `transient_dependency`; then the call. A covered directory is removed or moved whole.
- **A file write is the tool's own call** (`VfsCall.ToolAsync`, every path gated on served and on the tool
  offered and unasked), answered with the tool's own result or envelope; **a run is `VfsCall.ActionAsync`**: one
  bare action of exactly those words (`BareAction.Render`) on the action's directory, gated on `exec`, never a
  command line or a sandbox, 200 `{ stdout, stderr, exitCode }` (a failing action is its own answer).
- **A page's write is no turn's** (user's decision, 2026-11-28): a schedule or watch it writes fires as the
  viewer, to the default delivery (`delegations.md`, "A built app's ask delegates nothing"; an ask's still
  leaves nothing). `/schedules/jonas/**` covers a schedule's create, edit and remove.
- **A check's write is a validated no-op**: `ViewerRegistry.MockedCall`, chosen from the verified call token alone
  (nothing forwarded turns it on or off; an assertion's write, the preview's included, is real), is the same
  `AppWrite` and gates on a `VfsCall` seen through its `WriteMock` (`virtual-filesystem.md`), so nothing is signed
  or delegated. Refused, the
  envelope a real write gets; judged, the tool's success shape with `mocked: true` (`VfsCall.Answered`; a run of
  an action not there exits `BareAction.NotFoundExit` with `BareAction.NotFound`'s stderr).
- **The library's writes** (`apps.create`, `edit`, `remove`, `move`, `run`) throw `apps.ReadError` (with
  `operation`; the name published apps already catch), reported to `/_errors` as kind `write`. The library keeps
  none of them: a check lists them ("Checks").
- **The write rate** (`Writes:PerSessionPerMinute`, the apps server's appsettings alone, 30): counted per app
  session (`SessionMinutes`; a check's per viewport, `CheckWrites.Arrival.Viewport`, so its page writes as at
  any one size), after it is settled and before its body is read; past it 429 `rate_limited`, retryable once
  its minute is out (`AppCalls.WritesCapped`), `no-store`. Reads are never counted; `/_errors` counts its own.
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
- **Nor is a write**, and **what was written is this server's word, never the page's**: every write the check's
  session forwarded is a `writes` entry as `AppPages.CallAsync` answered it (`CheckWrites`, kept on the session, under
  the viewport it arrived in, in the order answered, never content or edits), so one made around the library or by a
  worker is listed and an answer an app's own service worker made up is not: under 400, mocked where the answer says
  so (`WriteMock.MockedField`); 400 to 499 with the tools' envelope, refused (`errorCode`, `message`), its console
  line dropped; anything else, as the page was answered, a failed request. Summary lines `mocked write: <operation>
  <path> [words] [(exit <n>)]` (the exit only where it is not 0) and `refused write: <code>: <message>`; neither
  changes the exit code.
- **An assertion's `await apps.writes()` reads that record**, never a copy the page keeps: its viewport's `{ writes,
  askWrites, notifications }` as the report lists them (`ViewportWrites.Listed`, the one projection). Its `apps` is the page's own
  with `writes` laid over it (`AppChecks.WritesMember`), run through the browser's protocol and held by a handle, so
  the page has no name to replace, define first or shadow. **It answers once every write the page sent before
  asking is answered** — `Network.requestWillBeSent` on the session the assertion runs on, so seen before the ask
  (Playwright's request events, behind its routing, are not; a replaced document's are dropped at its
  `Page.frameNavigated`) — **and every write the server is answering is kept**
  (`ViewportWrites.AnsweredAsync`: the server keeps a write before answering it); asks are never waited on, listed
  once answered. Residual: a write a worker sends (a service worker's too, though it answered the page first) is
  there once the server has it. No sleep, no poll.
- **Nor is a failed ask**: a `/_ask` on the preview answered 400 or worse **with the tools' envelope** (any
  status: 400, 410, 422, 429, 503, 504) is a `failedAsks` entry (status, the ask's `text` when sent as JSON,
  code, message, hint, and the preview's `reply` or `failure`), its console line dropped, a summary line
  `failed ask: <code>: <message>` with what the agent said or the reply beside it; an envelope naming no
  code is `internal_error`, as the taxonomy reads one (`AppChecks.ReadFailedAsk`); an answer that is no
  envelope (the origin's 404, fields that are not strings) stays a failed request. Neither changes the exit code.
- **A check's notifications reach nobody** (`NotificationRequests.MockedAsync`, chosen by the session's verified
  `ViewerProof.CheckCall` alone): judged as real ones are (shape, the page's limit under its viewport, whether they
  are on), answered `mocked: true`, and nothing looked up, kept, counted toward anyone's day or sent.
  `NotificationsOn` is the viewport's own. Each word but `status` is kept
  on `CheckWrites` before it is answered (`AppNotificationEntry`), on a write's terms: the report's and
  `apps.writes()`'s `notifications`, waited on as writes are, a `mocked notification:` or `refused notification:`
  line, no change to the exit code.
- **An ask's writes are listed under it**: an ask of the check's session whose turn wrote nowhere is an `askWrites`
  entry (`CheckAskWrites`, kept by `AgentAsks` on the session's `CheckWrites` as the agent said them), apart from
  `writes`; counted as `<n> mocked by asks`,
  each a `mocked write: … (by the ask: <text>)` line after the page's. Neither changes the exit code.
- **A check's asks are real turns** (`AppTurnAgentTests`, `AppsAsksTests`): the page asks as the check's
  person on its call token, against the tree's manifest and instructions, counted toward the app's cap,
  each waited on no longer than the check has left (`Checks:Settle` and every viewport reloading the page
  mean an ask made on load is made once per viewport).

- **A check runs the background script twice** (`BackgroundChecks`), once a check beside the viewports: the tree's
  script under the tree's manifest, on the call's own token (never an assertion), from empty state and then from what
  the first saved (empty again, and said so, where that did not end `done`). Both hold **one** turn, whose wait and
  runs end with the check (`cut short`, `never started`). Reads and fetches are real; notifications are judged,
  against the check's own count, and told to nobody. No real state is read or kept, and nothing goes to the app's errors.
  Any run that is not `done`, and a script that could not be run, makes the check exit 1. Each run's `took` is shown
  beside the `limit`: from four fifths of it (`CheckScriptRun.IsClose`) a run that is `done` has a `warning`, and the
  check passes; one out of time fails naming the calls it was `waitingOn`, so a slow service isn't "fixed" in the script. What a run said and was
  refused is kept as it goes (`ScriptRecord`, a check's alone), so one cut short still has it.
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
  empty `Checks:Browser:Endpoint` launches it here; set, it connects to the Playwright server. Every check
  reaches its browser through **one Playwright driver** (`CheckDriver`, a Node process of half a second and
  more), started again only when it no longer answers: a browser one check could not have, through a driver
  that still answers, is that check's failure, since closing the driver ends every other check's browser.
- **`apps-browser`** (`DeploymentConformanceTests` pins it): `run-server --unsafe` (without it the server
  drops `args` and `chromiumSandbox`) on **port 10080, a Chromium-restricted port**, so no page can dial the
  launcher; **no secret, setting, volume, port or capability**, read-only; on a network with `mcp-apps`
  alone, **`internal: true`** — no route to the LAN, the host or the internet, nothing shared with Redis,
  the agent or accounts. Its seccomp profile is Docker's default plus namespace `clone`/`unshare` and
  `chroot`; a host refusing a user namespace is fixed on the host, never with `--no-sandbox`.
- **This server reaches an address an app chose through `PublicDialler` alone** (`McpServerApps/Egress`): the
  host resolved **once** and refused unless **every** address is public (`EgressAddresses.IsPublic`, default
  deny), then **dialled at a judged address, never the name again** (no DNS rebinding). An HTTP client for such
  an address is built on its `CreateHandler` (no proxy, redirects, cookies or trace header, TLS held to the
  name; never asked for HTTP/3, which skips the callback); a refused address is the `NotPublicAddressException`
  inside its `HttpRequestException`. Tests replace the network below it (`IEgressNetwork`, `ArrangedNetwork`).
- **The egress proxy is the browser's one way out** (`CheckEgress`): **CONNECT only**, dialled by `PublicDialler`;
  a redirect's hop is a new CONNECT. A raw listener (`Listeners.Egress`) outside the MCP gate and the pages listener, bound on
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
  each other), within its deadline, which runs from the ask; the wait and the deadline are spans of the
  passing clock (`GetElapsedTime`), never wall-clock differences, which WSL steps by a second or more; only a
  wait that outlasts it is refused `permission_denied` naming the limit, and the summary says how long it waited. The deadline closes the
  browser; the summary names a viewport cut short (how many assertions ran), those never opened and an
  icon not drawn. Piped in a sandbox command, `./check` is a bridged action: `ACTION_WITHIN`
  (`sandbox-runtime/src/vfs/http.rs`) outlasts the deadline (`DeploymentConformanceTests`).

## The apps runner

Where a background script runs (`DockerCompose/apps-runner`: `launcher.mjs`, `bootstrap.mjs`; spec
`.scratch/app-notifications/spec.md`): a container of its own holding no secret, setting, volume, port, capability
or scratch space, on an `internal` network with `mcp-apps` alone, one Deno process a run with **no permissions**
(`DeploymentConformanceTests` pins it all, and Deno by version and digest). A change to either file, to Deno or to
the container's limits reruns `Tests/Integration/AppsRunner` **and the thousands of rounds ticket 01 records**:
each failure those answer is a few in a thousand, which the suite's rounds will miss.

- **A script is never a file nor a module, and no run's data is written to disk.** It comes over standard input
  and is evaluated as an async function's body. Deno loads a module's static imports, and its literal dynamic
  ones, **without asking its read permission**: a script run as a file read another's. Never relax this to
  support modules. `bootstrap.mjs` is the one file a script can read (as text: Deno has it loaded), so nothing
  secret, and nothing of anybody's, goes in it. `node:net` reports a refusal on its `error` event, never by throwing.
- **One script at a time**, held by the launcher (`busy` otherwise), the next taken only once the last one's
  process has ended: no other script to read under `/proc`, or for the kernel to end in the greedy one's place.
- **Memory is bounded by the container** (`mem_limit`, no swap): the heap limit covers neither typed arrays nor
  WASM memory. Four things together make that safe, and none is enough alone:
  - the launcher **keeps Deno's own files in memory** before it listens, and **again before each script**; what it cannot
    keep starts nothing (`keepInMemory`; `WhatWasTakenOutOfMemory_IsBackBeforeAScriptRuns`). The kernel may take a
    file's pages out of a locked mapping, and then `VmLck` is as it was: only what is there (`Rss` of what is locked) says so. The container's limit counts them (96 of its 352 MB) and
    `memlock` allows them. Where it was the first to read them, as the deployed one is, a script out of memory was
    never ended: the kernel dropped some of Deno each time, and it was read off the disk again without end, which
    stalled the whole machine. No test can be that first reader: the thousands of rounds are (ticket 01 of
    `.scratch/app-notifications`), **with the container's disk reads capped**;
  - the launcher is **exempt** (`oom_score_adj: -1000`) and a script's process raises its own score before it
    becomes Deno: with a score that was only lower, the kernel ended the launcher too;
  - a process **waits for the memory the last one left** before it becomes Deno, since an ended process is gone
    before its memory is. **Cached files are not counted** (`AContainerFullOfCachedFiles_StartsAScriptAtOnce`):
    Deno's own stay, and the kernel gives the rest back as they are needed;
  - a script is **sent only to a process that has said it is ready**, and one that fails before that has run
    none of it and is started again (`START_WITHIN`, then `unstarted`): with the container still full, even the
    shell could not start.
- **Whatever its process says is a stranger's**: strict lines (`read` in `launcher.mjs`), each kind's own fields
  alone, bounded a line, in all, in number and in what it is answered (`protocol`, `output`). The bootstrap
  shares the script's process, so nothing in it is security. A run is its connection's: nothing in a message
  says whose it is, and nothing that opens anything is ever sent here.
- **How a run ended is how its process did**: the bootstrap says `done` only as the process runs out of things to
  do, and what fails before then, once the script's body has returned too, as `threw`. **So is ending before
  a call was answered** (`AScriptThatEndsBeforeACallIsAnswered_Threw_AndNamesIt`): none is answered once the body
  has returned, so what was to follow is lost, and its state would be kept for something never done. A rejection or error
  the script's own listener prevents still counts, since the bootstrap hears it first. The launcher takes no
  `done` from a process that then failed (`died` or `memory`).
- **Its outcomes** (`end.outcome`): `done`, `threw` (its `error`), `deadline` (30 s at most from when it is
  ready, a backstop over the server's 5; a worker or timer left going is still running), `memory`, `output`, `protocol`, `died`, and with none
  of the script run, `busy` and `unstarted`. A lost connection ends its script.

## Runtime errors

What a page met in somebody's browser (wire in `Domain/Apps/AppErrors`), for the agent to read.

- **The client library reports** uncaught errors, rejections, failed reads, failed writes and failed asks to
  `POST /_errors`; a thrown value that is no Error is named by its type alone, so what the app held never
  leaves the page. A failed ask (kind `ask`, `AppErrorAsk`) carries its envelope's code, message and hint
  alone — **never the ask's text, schema, images or a `reply`/`failure` riding on the envelope** (the strict
  shape refuses them); a refused notification (kind `notify`) and refused settings (kind `settings`, `AppErrorPicked`) likewise. A failed write (kind `write`, `AppErrorWrite`, a 429
  included) carries its operation, path, the other end where `AppCalls.WriteTargets` names one, and the
  envelope — **never its content, edits or words**.
- **`POST /_errors`** (`AppErrorReports`): from a page of that origin alone, settled as a read (the one
  404). **The body is the page's word only for what went wrong**, parsed strictly (`AppErrorReport.Parse`);
  **the server stamps the rest** (time, user agent, viewer, origin, `retryable` from this side's taxonomy);
  `Errors:PerSessionPerMinute`, then 429.
- **Only the author's own report keeps the page's text.** A member's is **reduced** (`AppErrorReduction`):
  kind, a standard error name, frames and route only where they name a file the origin serves (in the
  origin's own spelling), a read's operation, mount point (only one the manifest reads) and code, a write's
  operation, code and each end's mount point only where a granted write pattern names it
  (`AppErrorReduction.Write`), an ask's code alone (no error type), and `reduced`
  (`AppErrorReduction.Note`), a background run's how it ended and its places in the served script
  ("Background scripts"). No message, stack, user agent or hint: a bounded numeric channel, so
  an error carries nothing past the approved reach.
- **Kept** at `<app>/errors` (`AppErrorLog`: newest first, the newest `Errors:Kept`, written unescaped since
  it is never served; never committed or counted; a deleted app's report is dropped), shown read-only at
  `/<slug>/errors`.
- **The operator sees** an `AppRuntimeError` `ErrorEvent` under **the app's own household** — a member's
  without their text. **A check's report is answered 204 and kept nowhere** (`report.json` already shows
  it).
