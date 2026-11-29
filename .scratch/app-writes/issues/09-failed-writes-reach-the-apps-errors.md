# 09: Failed writes reach the app's errors

**What to build:** A write that fails in somebody's browser is reported, so the author's agent can fix it. The client library reports a failed write as kind `write` (operation, path, the envelope's code, message and hint). The author's own report keeps them; a member's is reduced to the operation, the mount point (only one the manifest's writes name) and the code. A check's report is kept nowhere, as today. See spec "Runtime errors".

**Blocked by:** 01

**Status:** done

- [x] `AppErrorReport.Parse` accepts the `write` kind strictly and refuses unknown fields.
- [x] `AppsRuntimeErrorsTests`: the author's write error keeps its text; a member's is reduced and carries `reduced`; the operator sees an `AppRuntimeError` under the app's household.
- [x] A check's write error is answered 204 and kept nowhere.

## Comments

**Done (2026-11-28).** What 05-10 build on:

- **The shape**: `AppErrors.Kinds.Write` (`"write"`, in `Kinds.All`), `AppErrorReport.Write` /
  `AppErrorEntry.Write` of type `AppErrorWrite { operation, path?, destination?, envelope }`. Strict as the
  others: `operation` one of `AppReads.Operations.Writes`; `path` and `destination` virtual paths (`/`, at
  most `MaxRoute`); `destination` given for a `move` alone; the envelope judged as a read's
  (`write.envelope`); `write` given for kind `write` and no other; any other field (`content`, `edits`,
  `args`) refuses the report whole.
- **The library** (`AppOriginFiles.Reader`): a refused write is now reported (the "writes are not reported"
  branch is gone): kind `write`, message the envelope's (else "The write failed."), `write.path` the call's
  path (a move's source), `write.destination` a move's `destinationPath`, envelope code/message/hint. Never
  the content, edits or a run's words. Dedupe key gained the write's operation, path and destination. A 429
  from 04's rate is reported like any refusal (it spends the separate `/_errors` minute, at most ten a page).
- **The reduction** for another member: `AppErrorReduction.Write(write, writes)` keeps the operation, the
  envelope's code and each end's mount point only where a write pattern **of the served manifest** names it
  (each pattern's first segment, patterns `IsWritePattern` refuses ignored). The served manifest is the
  granted one, so **today a shared app's member report keeps no mount** (`AppPages.Granted` still sets
  `Writes = []`); once 05 narrows writes to the approval, an approved pattern's mount is kept with no change
  here. A mount the app only reads is not kept for a write. No error `name` (as for an ask: the message is the
  envelope's words). The operator's `AppRuntimeError` message is `<label>: write: <code>` for a member,
  the author's message for the author.
- **A check's write report** is 204 and kept nowhere, as every check report (it returns before parsing).
- **Skill**: `AppsSkillTests` does not hold error kinds to the skill, so the skill is untouched; 10 may say
  that failed writes reach `/apps/<slug>/errors`.
- Tests: `AppsRuntimeErrorsTests.ARefusedWrite_IsKept_WithItsOperationPathsAndEnvelope` (new), eight new
  `AReportOutsideTheShape_IsRefused_AndNotKept` cases, a write in
  `AnotherMembersReport_KeepsOnlyWhatTheServerChecks_AndNoTextThePageWrote` (reduced, no mount, the
  operator's event) and in `AChecksReport_IsAnsweredButKeptNowhere_AndNeverReachesTheOperator`;
  `Tests/Unit/Domain/Apps/AppErrorReductionTests.cs` (new: mounts kept only where a write pattern names
  them, a move's destination, no grant keeps none); `AppsServingInABrowserTests.APublishedAppThatThrows_…`
  now has an uncaught move reported once as a `write` with its destination.
- **Not shown**: a member's report keeping an approved write mount over the wire (needs 05's approval of
  writes; unit-pinned only). 05 could add one assertion to the member test once `AppReach.Writes` exists.
- Review pass B: `AppErrorWrite` stays its own strict inbound shape (no words, mocked or exit code), sharing
  `AppCalls.WriteTargets` for which operation has a destination; `AppReads.Operations` is `AppCalls.Operations`.
- Review pass D: the approved mount is shown over the wire.
  `AppsRuntimeErrorsTests.AnotherMembersFailedWrite_KeepsTheMountOfAnApprovedPattern_AndCutsOneOnlyTheManifestAsks`:
  a shared app asking `/timers` and `/notes/lists/**`, approved `/timers` alone; a member's failed writes posted to
  `/_errors` keep `/timers` at either end of a move and cut `/notes`, which only the manifest asks. Red with
  `AppReach.Within` not narrowing writes. (Members here are a household's; no union mount is narrowed by an app's
  grant anywhere, so there was no union-member reduction to test.)
