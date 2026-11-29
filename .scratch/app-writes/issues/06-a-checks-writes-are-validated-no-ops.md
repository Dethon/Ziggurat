# 06: A check's writes are validated no-ops

**What to build:** During `./check`, nothing a page writes happens. The agent decides from the check's call token (`CheckCallVerifier`), never from the page's word or the request body, and judges each write as it would a real one: grant, offered tool and whitelist, argument shape, and what the target must be (create: a text-authoring mount, nothing there without `overwrite`; edit: the edits apply to the file as read; remove: something is there; move: the source is there and both ends resolve; run: an action file is at the path). Then it changes nothing and answers the tool's success shape with `mocked: true` (a run: exit code 0, empty output). A write on a viewer's assertion is always real. See spec "The mock".

**Blocked by:** 02

**Status:** done

- [x] Over the wire under a check token: each of the five operations answers `mocked: true` and the mount is unchanged afterwards (a schedule is not stored, a timer does not ring, the HA fake records no call).
- [x] Under a check token, each of these is refused with the envelope a real write would get: a mocked edit whose old text does not match, a create over an existing file without `overwrite`, a remove of nothing, a run of a missing action, and a path outside the patterns.
- [x] The same requests on a viewer's assertion write for real, the author's preview included.
- [x] Nothing in the request the apps server forwards can turn the mock on or off.

## Comments

**Done (2026-11-28).** What 07, 08 build on:

- **The judging-without-running API on `VfsCall`**: `Admit(paths, toolName)` → `FsResult<IReadOnlyList<FileSystemResolution>>` is `ToolAsync`'s own gate (every path served, then the tool offered and unasked, the one private `Gate` both use) plus every path resolved and bound to the call's caller (the private `Admitted`, which the bridge's `Resolve<T>` now goes through too), plus the first path's mount publishing the tool (`FileSystemMount.Capabilities`; empty means unknown and passes; refused `unsupported_operation` in the backend's words, "The <fs> filesystem does not support '<tool>'"). `AdmitAction(path)` is `ActionAsync`'s gate (exec on the action's directory) and answers the action file's own resolution. `VfsCall.WholeAsync(resolution, path, maxFileBytes, ct)` (internal static) is the byte read's core, bytes else the rendered text, under the ceiling; `ReadAsync` is gate + it. Neither dry entry records anything in the change log.
- **The judgment of the target is `MockedWrite`** (`Domain/Tools/FileSystem/Bridge/MockedWrite.cs`, static, taking resolutions and typed arguments, no `VfsCall`), so 08's tool pipeline can call it with resolutions of its own: `CreateAsync`, `EditAsync(…, maxFileBytes, …)`, `RemoveAsync`, `MoveAsync` answer a `JsonNode` (the mocked success shape or the envelope); `RunAsync(actionResolution, path, ct)` answers null or the refusal. What is there is the mount's `InfoAsync` alone (`not_found` read as nothing there). No parent-listing fallback: a proxied mount without `fs_info` answers `internal_error` "Unknown tool", never `unsupported_operation`, so a check on such a mount is refused where the real write might not be; every shipped write mount has info.
- **Mocked shapes** (each `FsResultContract.ToNode` of the tool's own record, then `mocked: true`; paths always the caller's own):
  - create `{ status: "created", filePath, size, lines, mocked }` (size and lines from the content as `TextCreateTool` counts them, `FormatFileSize` now internal);
  - edit `{ status: "success", filePath, totalOccurrencesReplaced, edits: [{ occurrencesReplaced, affectedLines }], mocked }` from `TextEditTool.Apply`;
  - remove `{ status: "success", message: "Nothing was removed: a check's writes are mocked.", originalPath, trashPath: "", mocked }`;
  - move `{ status: "ok", source, destination, mocked }` (no `bytes`, as a native move);
  - run `{ stdout: "", stderr: "", exitCode: 0, mocked: true }` (`AppWrite.Ran`).
- **Refusals**, each the code a real write gets (`ACheckWriteTheRealOneWouldRefuse_IsRefusedWithItsEnvelope` sends each both ways and compares codes): an edit's unmatched, doubled or empty edits `invalid_argument` (`TextEditTool`'s words; the virtual mounts' own loops, `TextEdits.Apply`, are looser and word it "Text not found", so a mocked edit of a schedule or watch may be refused where the mount would have taken it — doubled text without `replaceAll`); create over a file (or a hidden entry) without `overwrite` `already_exists`; remove or move of nothing `not_found`; a mount not publishing the tool `unsupported_operation` (a timer's edit); a run of a missing action `not_found` and of a non-action `invalid_argument` — **a divergence**: a real run of a missing action reaches the catalog and answers 200 with its own exit (127 on the fixture). 07's report should show that refusal as a refused write.
- **Not judged** (spec: "what only the mount can read"): content (a `schedule.json`'s fields, a `timer.json`'s), an action's words, a disk's allowed extensions for a create, a create's `createDirectories: false` over a missing parent, whether a move's destination is taken, a cross-mount move's move-out check. A move's capability is read off the source mount's `move`, so a cross-mount move from a mount with no native move is refused where a transfer might work. The mount's own status/message words are not mirrored, and a create aimed at a directory (`/timers/pasta`, `/schedules/jonas/<id>`) echoes that path rather than the file it would land in.
- **Gated on the write's tool alone**: an agent whitelisted only for `text_edit` and `remove` has both mocked (`ACheckWrite_IsGatedOnItsOwnToolAlone`), since the probes run on the resolved backend, not through the bridge's `info`/`file_read`-gated `AttrAsync`/`ReadAsync`.
- **Nothing is signed**: the mock never reaches a backend's write, so no delegation (03) arises (`AppWritesLaterTurnsTests.AChecksSchedule_IsNeverStored_AndItsEditChangesNothing`, `AChecksHomeWatch_IsNeverSet`). The schedule's mocked edit is judged against the mount's rendered text (no blob read there, `WholeAsync`'s fallback), unnumbered.
- **On/off**: decided by `AppReader`'s `byCheck` (the verified token) alone; `mocked`/`check` arguments and invented headers change nothing (`NothingForwarded_TurnsTheMockOnOrOff`). The author's preview on an assertion stays real (`AppsWritesTests.TheWritesForwarded_AreTheOriginsOwnManifests`, unchanged).
- **For 07**: a check's write is now 200 with `mocked: true`, or 422 with the envelope as before — the page's `apps.create` etc. resolve with the mocked answer, so `apps.writes` can keep it as is. Check summaries still list a refused write under `refusedReads` until 07 splits them.
- **For 08**: `MockedWrite` never reaches `McpFileSystemBackend.LeavesALaterTurnRefused`, so a check's ask writing a schedule or a watch must still be refused (as an asked call, before the mock), as every ask's is; then build the ask's mock on `MockedWrite` with resolutions from the turn's registry (`registry.Resolve` bound as the tool binds, `ToolCaller`), gated on the file tool's own whitelist as the tool pipeline already is; the mount-publishes-the-tool check lives in `VfsCall.Admit` (`Unoffered`), so 08 needs it too (or lifts it beside `MockedWrite`); the run's shape there is the exec tool's (`FsExecResult`), not `AppWrite.Ran`.
- **Skill**: one word, "a check's writes are refused" → "are mocked" (shorter, snapshot regenerated by hand; ticket 10 rewrites the section). It shares a line with "A shared app writes nothing yet", which 05 may change.
- **Fixture**: `HomeActionsServer`'s mount answers `InfoAsync` (an entity a directory, a catalog name an action under it or at the root, nothing else there), as the home's mount does.
- Tests: `AppWritesApiTests` — `ACheck_RunsNothing_AnsweredAsAnActionThatEndedWellAndMocked`, `ACheck_CreatesEditsRemovesAndMovesNothing_AnsweredAsTheToolWouldBeAndMocked` (both rewritten from the refusal), `ACheckWriteTheRealOneWouldRefuse_IsRefusedWithItsEnvelope` (8 cases incl. a numbered `"1: milk"` old text), `ACheckRunOfAMissingAction_IsNotFound_AndNothingRuns`, `ACheckWrite_IsGatedOnItsOwnToolAlone`, `AChecksTimer_IsNeverArmed_AndItsCancelCancelsNothing`, `NothingForwarded_TurnsTheMockOnOrOff`, and both whitelist tests now a theory over viewer and check; `AppWritesLaterTurnsTests.AChecksSchedule_IsNeverStored_AndItsEditChangesNothing` and `AChecksHomeWatch_IsNeverSet` (there for the scheduling and home-watch fixtures).

**Review pass A (2026-11-29).** The mock is rebuilt as one layer shared with 08's asks; the API above is gone:

- `VfsCall.Admit`, `AdmitAction` and `Unoffered` and `MockedWrite` are deleted. A check's page write is the same
  `AppWrite` (no `byCheck`) on a `VfsCall` made `writesNowhere` (`ReadRegistry.Call(…, writesNowhere)`, from
  `AppReader`'s verified token alone): the real gate and the real tool or action call run, and every mount they
  resolve is seen through a `WriteMock` (`Domain/Tools/FileSystem/WriteMock.cs`) — a `MockedBackend` view that reads
  as the mount and judges each write as its own call would be, then makes it nowhere. `VfsCall.Answered` stamps
  `mocked: true` on a success that judged a write (a run's answer too). The gate knows nothing of the mock.
- Refusals now come from their single sources: `FileSystemBackendBase.UnsupportedError` (built from the mount's
  published capabilities), `TextCreateTool.AlreadyExistsMessage`, `TextEditTool.NoEditsMessage`,
  `BlobWriteTool.AlreadyExistsMessage`. The predicate "the mount offers the tool" is `FileSystemMount.Offers`.
- Divergences listed above, fixed: an edit is judged by the target mount's own matching (declared
  `FileSystemBackendBase.EditMatching`, published `editMatching`; schedules, watches and the print queue `First`),
  and the schedules mount now refuses an old text not in `schedule.json` rather than answering an unchanged save; a
  cross-mount move is judged by the real `Transfer` over the views (move-out check, nothing at the destination
  unless overwrite, the source removable), never the source's `move`; a run of a missing action, or of a file that
  is no action, answers 200 exit 127 with `BareAction.NotFound`'s stderr, as the catalogs do (`not_found` no more).
- Residual: a mocked cross-mount byte write cannot tell a destination that takes no bytes (the proxy's advertised
  `fs_blob_write` is not on `FileSystemMount`), so such a transfer is mocked where the real one is refused
  `unsupported_operation`. Remove and move answers now say "this call's writes are made nowhere".
- Review pass B: `ReadRegistry.Call(…, writesNowhere)` is two entry points, `ViewerRegistry.Call` and
  `ViewerRegistry.MockedCall`; `VfsCall` takes the `WriteMock` itself, never a flag. The `mocked` field is
  `WriteMock.MockedField`.
- Review pass C: the residual above is closed. `FileSystemMount.TakesBytes` (discovery: the mount's operations name
  `fs_blob_write`; a union only where every member does; true for a mount registered without discovery) is judged
  first by `MockedBackend.WriteChunksAsync`, which throws the backend's own `NotSupportedException` words
  (`FileSystemBackendBase.UnsupportedMessage`, now the proxy's too), so `Transfer` answers the mock exactly as the
  real transfer: a file's move `unsupported_operation`, a directory's entry by entry.
  `AppWritesApiTests.ACheckMoveOntoAMountTakingNoBytes_IsAnsweredAsTheRealTransferIs` (byte-equal to the real
  answer), `McpFileSystemMountReadTests.WhetherTheMountTakesBytes_IsCarriedOnTheMount`,
  `VirtualFileSystemRegistryTests.TryMount_AUnion_TakesBytesWhereEveryMemberDoes`.
