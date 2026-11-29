# 07: The check report shows the writes

**What to build:** The agent sees what each button would have done. `report.json` gains `writes`, one entry per write in each viewport: operation, path (a move's both ends), words, and either `mocked: true` or the envelope's code and message. A refused write (422 with the tools' envelope) is such an entry, not a failed request, and its console line is dropped. `AppActions.CheckSummary` gains `mocked write: …` and `refused write: <code>: <message>` lines, capped and clipped like the other lines; neither changes the exit code. During a check the client library keeps the page's write answers, in order, on a read-only `apps.writes`, so an assertion file can see what a press wrote; it is empty outside a check. See spec "The check's report".

**Blocked by:** 06

**Status:** done

- [x] Real Chromium (`AppChecksTests`): a page that runs an action on load and creates a file on a click shows both as mocked entries and summary lines; nothing changed in the mount.
- [x] A refused write appears as a `refused write` line, not a failed request, and the exit code is unchanged.
- [x] An assertion that clicks a button and reads `apps.writes` passes when the expected write is there and fails when it is not.
- [x] `apps.writes` is empty on the preview outside a check and on the published origin.

## Comments

**Done (2026-11-28).** What 08, 10 build on:

- **The report's entry** is `CheckWrite` (`McpServerApps/Checks/AppChecks.cs`), each viewport's `writes`, in the
  order answered: `{ operation, path?, destination?, args?, mocked?, errorCode?, message? }` (nulls omitted).
  `path` is a create's or edit's `filePath`, a remove's or run's `path`, a move's `sourcePath` with
  `destination` its `destinationPath`; `args` a run's words (`[]` when it sent none), never a create's content
  or an edit's edits. Under 400 it is `mocked: true` where the answer's own `mocked` says so (a body gone before
  it was read is an entry with neither); 400 to 499 with the tools' envelope (422, and 04's 429
  `quota_exceeded`) is refused, `errorCode` and `message` as `ToolErrorResult.FromEnvelope` reads them, its
  console line dropped (`EnvelopeUrls`); anything else 400 or worse (the origin's 404, a 5xx, an envelope at
  503 included, a body whose fields are not the envelope's types) stays a failed request. A POST alone: a
  navigation to `/_vfs/create` is answered with the app's index (the client-route fallback), no write. Read off the network (`AppChecks.ReadWrite(operation, status, asked, answer)`,
  internal, unit-pinned in `Tests/Unit/McpServerApps/AppChecksWriteTests.cs`), never from the library, so a
  page's own `fetch('/_vfs/create')` is listed too. A refused write no longer lands in `refusedReads`.
- **The summary**: the counts line gains `<n> mocked and <m> refused writes`; detail lines
  `refused write: <code>: <message>` after the failed asks, then `mocked write: <operation> <path>
  [<destination>] [words]` **last**, so the 12-line cap cuts mocked writes before anything that went wrong
  (words quoted by `BareAction.Quote`, now public). A non-refused entry not said mocked reads `write: …`.
  Exit code unchanged.
- **`apps.writes`**: a getter on the frozen `apps` object answering a frozen copy of frozen entries of the same
  shape and order (refusals kept only for 400-499 with an envelope, mirroring the report). **How the library
  knows it is in a check**: the server serves different bytes. `AppOriginFiles.Reader(inCheck)` bakes the flag
  into the closure; `Library`/`Module` are the `inCheck: false` builds (unchanged names, so `_filesStamp`,
  the published version and `AppsSkillTests`' regexes read them as before), `CheckLibrary`/`CheckModule` the
  check's; `AppPages.GeneratedAsync` serves the check's build when the settled session's proof is
  `ViewerProof.CheckCall` (only `AppSessions.OpenCheck` makes one). Nothing the page sends, sets or receives
  (a global, meta tag, header, the answer's `mocked`) turns it on. `writes` is **not** a named export of the
  module (an export would be the value at import), so `AppsSkillTests`' export list is unchanged.
- **For 08**: an ask's mocked writes are to be listed "under that ask": `FailedAsk` covers only failed asks,
  so a successful ask's entry needs a report field of its own (e.g. `asks` per viewport, or `writes` on an ask
  entry); reuse `CheckWrite` for each of the ask's mocked writes, and add a summary line each in the same
  `mocked write: …` shape (perhaps prefixed by the ask) so 10 teaches one format. Today a successful `/_ask`
  is not read by the check at all (`page.Response` only looks at status 400 or worse there).
- **For 10**: the skill should teach `apps.writes` (read it on `apps`, not as an import), the report's
  `writes` keys above, and the two summary lines. `AppsSkillTests` forced nothing here (skill untouched,
  budget untouched); 10 can hold `writes`' keys to `CheckWrite`'s web names as `AFailedAsksEntry_IsNamedAsTheReportWritesIt` does.
- Tests: `AppChecksTests.AChecksWrites_AreReportedAsMockedWrites_AndNothingIsWritten` (a run on load and a
  click's create, both mocked entries and lines; `HomeActionsServer.Ran` empty, no file on disk),
  `AnAssertionReadingAppsWrites_PassesOnTheWriteThePressMade_AndFailsOnOneItNeverMade`,
  `ARefusedWrite_IsReportedAsARefusedWrite_NotAsAFailedRequest_AndFailsNothing` (`already_exists`, then a 429
  at `PerSessionPerMinute = 1`; exit 0); `AppsServingInABrowserTests.OutsideACheck_AppsWritesIsEmpty_AfterARealWrite_OnThePreviewAndThePublishedOrigin`
  (a real create, then a push and an assignment that change nothing); `AppChecksWriteTests` (unit).
- Deploy: `BareAction` is in Domain, so base-sdk first.

**Review pass A (2026-11-29).** A run's entry also carries its answered `exitCode` (`CheckWrite.ExitCode`, `apps.writes`,
an ask's `AppAskWrite.ExitCode`), since a check's run of an action not there now answers 200 exit 127 as the real run
does; the summary line ends `(exit N)` where N is not 0. The skill names `exitCode` in the entry.
- Review pass B: `CheckWrite` is gone; a report entry, an ask's mocked write and what `apps.writes` keeps are
  one record, `Domain/Apps/AppWriteEntry` (field order operation, path, destination, args, exitCode, mocked,
  errorCode, message), its paths named by `AppCalls.WriteTargets`, which the library interpolates.
  `AppChecks.ReadWrite`/`ReadAskWrites` are private again, held through the report
  (`AppChecksTests.EachAnswerAPagesWriteGets_IsListedAsTheWriteItWas_OrAFailedRequest`, one check over a stub agent);
  `AppChecksWriteTests` is deleted. Its cases for malformed `mockedWrites` entries are gone with the tolerance:
  this server writes that field itself. The library now keeps a refused write only where the report reads its
  envelope (code and message absent or strings), which the new test found diverging.
- Review pass C: **what a check says was written is out of the page's hands.** Reading the network was forgeable:
  an app's own service worker answered `/_vfs/run` with a made-up `mocked: true` (Playwright reports that response
  like any other) and wrote unseen by page events. The report's `writes` and `askWrites` are now the apps
  server's own record (`McpServerApps/Checks/CheckWrites`, on the check's `AppSession.Writes`, one queue pair per
  viewport from `Begin`, each entry under the viewport it arrived in): `AppPages.CallAsync` keeps every write it
  answers before the page sees it (the 429 and withheld refusals read the body for the entry), `AgentAsks` each
  ask's mocked writes with `ask.Text` (so a form's ask now names its text too). The network is read only for a
  refusal's console line and failed requests. `CheckWrites.Read` is the one reading of an answer.
  `apps.writes`: the check adds an init script (`AppOriginFiles.CheckPin`) that pins the check's library on the
  preview as `window.__zigguratApps`, neither writable nor configurable, before any page script; `CheckLibrary`
  and `CheckModule` are `globalThis.apps ??= (pinned ?? a reader of their own)`, so the page behaves as it would
  outside a check, and the assertion wrapper binds `apps` to the pinned one. The library takes `fetch` as it was
  at its making. Residual: `apps.writes` is the library's own writes as it was answered, so a write made around it
  is on the report alone; an assertion runs in the page's realm, so a page rewriting the language's builtins can
  still mislead it, never the report. Tests: `APageDefiningItsOwnAppsFirst_CannotShowTheCheckAFakeWrite`,
  `APageReplacingAppsAfterItWrote_CannotHideTheWriteFromTheCheck`,
  `AnAppsOwnServiceWorker_CannotShowTheReportAFakeWrite_NorHideARealOne`,
  `APageReplacingFetch_CannotShowTheCheckAFakeWrite` (the library's captured `fetch`). Found on the way and fixed:
  a page that never read a write's answer body held the check to its deadline (the harness waited for the body);
  under 400 it is no longer read (`AWriteWhoseAnswerThePageNeverReads_DoesNotHoldTheCheckToItsDeadline`).
- Review pass D: a check's tests whose page asks, reads or writes on load no longer rely on that work ending
  within `Checks:Settle`: under load two asks' round trips outlast it, the viewport closes on the second (the
  agent gets a `/cancel`, the answering loop counts it) and the snapshot says "loading". The page keeps its
  work as a promise and an assertion file waits on it (`globalThis.loaded`/`asked`), the claim read off the
  assertion's message rather than the accessibility snapshot; `ListsAppAsync` attaches its button only once its
  load-time run answered, so its assertions wait for that too. Seen red, then green: the two ask cases with
  `Settle` at 50 ms and the stub's replies held (the `/cancel` counted as a turn; a 2-minute cancel). The read,
  refused-read, refused-write and lists cases were converted for the same shape but never seen red. No case
  now asserts the accessibility snapshot of what load-time calls rendered. The original failure's message
  was never found.
- Review pass E (2026-11-29): **the server's record is the only record.** `apps.writes` is now `await
  apps.writes()`, handed to an assertion by the harness and answering its viewport's `{ writes, askWrites }` off
  `CheckWrites` (`ViewportWrites.Listed`, the projection the report uses too), so a write made around the library
  (a raw `fetch` to `/_vfs/create`) is there as on the report — the residual pass C left. Delivered through the
  browser's protocol on the check's own CDP session (`Runtime.evaluate` makes the run, `Runtime.callFunctionOn` asks
  it `next()` and `deliver`s), held by its handle, so no name exists in the page to replace or shadow; the assertion's
  `apps` is the page's own with `writes` laid over it (`AppChecks.WritesMember`). Live: it answers once every write
  the page sent before asking is answered (`Network.requestWillBeSent` on that same session, ordered before the ask;
  Playwright's own request events, behind its routing, lagged the evaluate in over half of 200 probe rounds, the
  same-session events in none of 2,000, under a saturated machine too) and every write the server is answering is
  kept (`ViewportWrites.AnsweredAsync`; asks are not waited on). Deleted: the library's `keep`, `refusalOf`,
  `words`, `written` and `get writes()`, its captured `fetch`, the `inCheck` variant, `CheckPin`/`PinnedName`/
  `__zigguratApps`, `CheckLibrary`/`CheckModule`/`Checked` and `GeneratedAsync`'s check branch; the harness reads a
  write's answer only for `CheckWrites.IsRefusal`. With the captured `fetch` gone, a page replacing `fetch` answers
  the library itself, so its made-up run is forwarded nowhere and listed nowhere
  (`APageReplacingFetch_CannotShowTheCheckAFakeWrite` now shows only the create it sent through the real one).
  Tests: `APagesRawFetchWrites_AreOnAppsWrites_EachSentBeforeTheRead` (five unawaited raw creates),
  `AnAssertionAwaitingAppsWritesRightAfterAPress_…` (no wait on the press's promise), the pass C cases on the new
  read (a page pinning its own `apps` with a fake `writes()` first), the ask case's `askWrites`; each red first, and
  the first two red again with the browser-side wait taken out.
  Found on the way and fixed: a reload left the write its document sent waiting forever (no answer reaches the
  session once the document is gone), so the next assertion's read hung to the deadline; a main-frame
  `Page.frameNavigated` now drops them (`AnAssertionThatReloadsThePage_FailsAtOnce_AndAWriteItLeftHoldsNoLaterRead`).
- Flake fix (2026-11-29): `AChecksPastTheHouseholdsOrTheServersLimit_WaitForASlot_AndSaySo` failing once was **the
  wall clock, not the slots**. A check's wait and deadline were differences of `GetUtcNow()`, and WSL steps the wall
  clock by a second or more: caught in an unloaded loop, his "waited" came out at 480 ms (normally ~1.55 s, the
  summary's floor is 1 s) and the third's at -529 ms, so `his` said no wait. A step forward past the deadline would
  have stopped a check that waited the moment it started. `AppChecks` now takes the ask on both clocks (`Asked`):
  the remaining deadline and the report's `startedAt`/`finishedAt` run on `GetElapsedTime`, the wall time only
  anchors them and the session's end. Tests: `ACheckWaitingForASlot_SaysItsWaitAndKeepsItsDeadline_WhereverTheWallClockSteps`
  (-3 s and +5 min on a clock whose wall time steps apart from its passing time; both red first), and the limit case
  now waits for both waiters (`AppChecks.Waiting`), moves the checks' clock 2 s, and asserts `waited 2 s` for his and
  the third's (the server limit's half was asserted nowhere); with his check made to arrive 3 s late the old case
  went red and this one passes. Its held read now outlasts `AgentCalls`' 30 s timeout: with the neighbour's start
  delayed 31 s the case went red until it did. Both delays were temporary.

**Smoke pass 23 fixes (2026-11-29), D2.** A missing file read as bytes on Home Assistant's mounts (`apps.blob`,
`fs_blob_read` of `/watchers/nope/watch.json`) was `transient_dependency`, retryable, in a check's `refused read:` line
and to a page: the HA backends' byte stream throws its `not_found` as `FileSystemOperationException`, nothing on the
server's `fs_blob_read` path caught it, and the call-tool filter read it by its `IOException` base. Now the one fs_*
registrar (`FileSystemServerTools`, every server's) answers a thrown refusal as the envelope it carries, as an
`FsResult`'s error (hint kept, no `ToolCallFailed` logged), and `ToolError.CodeFor` reads its code. Tests:
`Tests/Integration/McpServers/FileSystemServerToolsTests` (fs_read and fs_blob_read alike `not_found` with the
backend's hint; a streamed write's `permission_denied` its own), `ToolErrorTaxonomyTests.AFileSystemRefusalThrown_IsMappedByItsOwnCode`,
all red first.
