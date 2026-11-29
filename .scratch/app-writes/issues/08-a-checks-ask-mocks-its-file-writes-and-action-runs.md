# 08: A check's ask mocks its file writes and action runs

**What to build:** An app that asks the agent to act is also safe to check. In a check's app turn (the turn arrived with a check call token), the agent's file tools' writes and action runs get the same validated no-op as ticket 06, decided in the tool pipeline from the turn's options and never from ambient state. A command line that is no bare action is refused in a check's ask. Other MCP tools run as today. On the preview, the ask's answer carries the writes it mocked (operation, path, words), as it carries `reply` and `failure`, and the check report lists them under that ask. See spec "The mock" and "The check's report".

**Blocked by:** 06, 07

**Status:** done

- [x] `AppTurnAgentTests`: a check's ask whose model (FakeOpenRouter) creates a timer and runs an HA action gets `mocked: true` results, and nothing changes.
- [x] A check's ask exec that is no bare action is refused with an app-specific refusal.
- [x] The same ask outside a check writes for real, and still never a schedule, watch or login.
- [x] The preview's ask answer carries the mocked writes; the published origin's never does.
- [x] The check report lists an ask's mocked writes under that ask, with a summary line each.

## Comments

**Done (2026-11-28).** What 10 builds on:

- **Where it is decided**: `CheckTurn` (`Domain/Agents/CheckTurn.cs`), one handle per turn that both says "mock"
  and keeps what was mocked. The conversation group makes it for an admitted message that kept its call token
  (`AppTurns.IsChecks`: only a check's ask keeps one past `Believed`, and admission believed it on that token
  alone), passes it on `TurnRunOptions.Check` (copied by `Clone`), `McpAgent` puts it on the chat options of an
  app turn only (`CheckTurn.OptionsKey`, beside `AsksNobodyKey`), and `ToolApprovalChatClient.InvokeWithMetricsAsync`
  puts it on each call's own arguments (`CheckTurn.ContextKey`, beside `ToolPermission` and the conversation). No
  ambient state, nothing on the persisted user message.
- **Interception point: inside each write tool, right after it resolves its path as its caller** —
  `VfsTextCreateTool`, `VfsTextEditTool`, `VfsRemoveTool`, `VfsMoveTool`, `VfsCopyTool`, `VfsExecTool` each read
  `CheckTurn.Of(arguments)` and hand the call to `MockedWrite.InCheckAsync` (the mount publishes the tool — the
  lifted `MockedWrite.Unoffered`, which `VfsCall.Unoffered` now calls too — then 06's judgment) or, for exec,
  `MockedWrite.RunInCheckAsync`. So the decision is one place (the approval client copies the handle from the
  options onto the call) and the dispatch six tool branches, held together by the fail-closed test below. Chosen over a function-carried mock in the approval client because the typed
  arguments are the real binder's (content and edits coercion included) and every approval-client gate has
  already run: `StartsLaterTurns` (a schedule or watch write refused as asked, never mocked —
  `ACheckAsksScheduleWrite_IsRefusedAsInAnyAsk_NotMocked`), the whitelist, the exec screen. Not `VfsCall.Admit`:
  its `Served` excludes the sandbox, where the real tool writes.
- **The exec**: `BareAction.Parse(command)` null is refused `permission_denied` (`MockedWrite.NoBareAction`, "In a
  check, an app's ask runs one action file by itself or nothing…", hint naming `./<name> <words>`); a bare
  action is judged at `<cwd>/<name>` (`MockedWrite.RunAsync`, so a missing action is `not_found`, a sandbox
  script `invalid_argument` "no action file") and answered `FsExecResult { stdout "", stderr "", exitCode 0,
  truncated false, timedOut false, durationMs 0, cwd: <the caller's path> }` + `mocked: true`. The bare name
  without `./` is no bare action to `Parse`, so it is refused too. **Ordering note**: the exec screen runs in the
  approval client before the tool, so a command headed for a screened shell (an outpost, the sandbox with a
  bridge) may meet the screen's unaskable refusal first; the app-specific refusal is what an unscreened mount
  (`/ha`, `/timers`) answers.
- **Copy** has its own judgment now (`MockedWrite.CopyAsync`, the source is there, as move), operation `copy`
  (`AppAskWrite.Copy`, an ask's alone; a page still has no copy).
- **Fail-closed guard**: `CheckTurnFileToolsTests` drives every tool `FileSystemToolFeature.GetTools` offers
  under a check against a recording mount, asserting nothing mutated and each write said back once; a tool with
  no case fails it by name. A mount publishing operations without the tool's is refused `unsupported_operation`.
- **The wire back** (agent → apps server): `ReplyContentType.MockedWrites`, content a JSON array of `AppAskWrite`
  (`Domain/Apps/AppAsks.cs`: `{ operation, path, destination?, args?, mocked: true }`, `CheckWrite`'s shape;
  `ChannelProtocol.SerializerOptions`). The group drains the handle after **each** update of the run
  (`ConversationGroup.WithMockedWrites`, a `MockedWritesContent` update made past the agent, so no history keeps
  it) and once more before the turn's end, because `AgentTurns` settles a reply on the `Error` chunk: a turn that
  fails after writing has already said them. `ReplyDispatcher` maps it, not counted as a first reply.
  `PendingTurn` collects them onto `TurnReply.MockedWrites` (the shared empty list when none, so reply equality
  holds); a chunk that is no list of writes says none. A decision: `TurnReply` (Mcp.Hosting, written for no one
  channel) now carries an apps type, `AppAskWrite`, empty for Sugary's turns.
- **The answer** (`AgentAsks`): `mockedWrites` (`AppAsks.MockedWritesField`) on the **preview alone**, on every
  answer a reply came to — 200 (`AppAskAnswer.MockedWrites`), 422 `invalid_reply`, the failed turn's envelope
  and `Unanswered` (`AppAsks.WithMockedWrites`) — never on the published origin, whatever the agent sent
  (`APublishedAsk_NeverAnswersMockedWrites`). None adds nothing.
- **The report**: per viewport `askWrites`, one `CheckAskWrites { status, text, writes: [CheckWrite…] }` per
  POST `/_ask` on the preview whose answer named any (whatever its status; `AppChecks.ReadAskWrites`, unit-pinned
  in `AppChecksWriteTests`), apart from the page's own `writes` and from `apps.writes` (the library is
  untouched). Summary: the counts line gains `<n> mocked by asks`; a detail line each,
  `mocked write: <operation> <path> [destination] [words] (by the ask: <text>)` (`(by an ask)` when the ask sent
  no JSON text), after the page's mocked writes, so the cap cuts them first. Exit code unchanged.
- **For 10**: teach `askWrites` and its line, and `mockedWrites` on the preview's answer;
  `AppsSkillTests.TheAskCall_TakesTheRequestsOptions_AndAnswersTheAnswersKeys` now leaves `mockedWrites` out of the
  answer keys it holds the skill to (a page's code never reads it) — 10 may hold it to the report section
  instead. The skill and its snapshot are untouched. Decide whether `copy` is worth a word (only an ask makes one).
- **Not judged / limits**: as 06 (content, an action's words); a copy's capability is read off the source mount,
  as a move's. A mocked create echoes the caller's path, never the file a directory-aimed create would land in,
  and drops the real create's coercion note. The edit is judged under `VfsBridgeSettings.DefaultMaxFileBytes`.
- Tests: `AppTurnAgentTests` — `ACheckAsksWritesAndActionRuns_AreMocked_AndSentBackOnItsReply_AndNothingChanges`,
  `TheSameAskOutsideACheck_WritesForReal_AndSendsNoMockedWrites`, `ACheckAsksRunOfNoAction_IsRefused_AndSentBackAsNothing`,
  `ACheckAsksCommandLine_ThatIsNoBareAction_IsRefused_AndNothingRuns`, `ACheckAsksScheduleWrite_IsRefusedAsInAnyAsk_NotMocked`,
  `ACheckAsksMockedWrites_AreSaidBeforeAFailureThatFollowsThem` (the chunk precedes the provider's error)
  (the kit gained a `/timers` and an `/ha` mount); `CheckTurnFileToolsTests` (unit); `AgentTurnsTests.AChecksMockedWrites_RideItsReply_AnsweredOrFailed`;
  `AppsAsksTests.APreviewAsk_AnswersTheWritesItsTurnMocked_BesideItsAnswerOrItsFailure`, `APublishedAsk_NeverAnswersMockedWrites`;
  `AppChecksTests.AnAsksMockedWrites_AreListedUnderThatAsk_WithASummaryLineEach`; `AppChecksWriteTests` (two).
  `ToolApprovalChatClientTests` untouched (the client only copies the handle).
- Deploy: `Domain` changed (`CheckTurn`, `AppAskWrite`, `ReplyContentType.MockedWrites`), so base-sdk first; then
  agent and mcp-apps together — an older apps server refuses the whole `send_reply` of a `MockedWrites` chunk
  (an unknown enum value), which only a check's ask sends.

**Review pass A (2026-11-29).** Restructured; behaviour as above unless said:

- `CheckTurn` is gone, and so are the six `CheckTurn.Of(arguments)` branches: the file tools are byte for byte
  master's. The turn carries a generic `MockedWrites` (`Domain/Tools/FileSystem`; `TurnRunOptions.MockedWrites` →
  chat options → each call's arguments, as before). `MockedWrites.Carried` wraps every file tool
  `FileSystemToolFeature` offers: a call carrying the turn's `MockedWrites` runs under a `WriteMock` of its own, put
  on its arguments, which `ToolCaller` applies after binding — the same layer as 06's page writes. A success that
  judged a write is answered with `mocked: true` and kept as a `MockedCall` (tool, arguments, answer); the apps side
  reads it as the ask's write (`AppAskWrite.Of`, in `Domain/Apps`). `MockedBackend` is no `IBridgedExecBackend`, so
  an exec under the mock never reaches a sandbox (`MockedWritesTests.AnExecInACheckAsk_NeverReachesTheSandbox`).
- `CheckTurnFileToolsTests` is `MockedWritesTests`: every offered tool still needs a case, and a call that mocked a
  write with no `AppAskWrite.Of` reading fails naming the tool. The virtual-filesystem rule's line demanding a
  branch per write tool is replaced by "A call may write nowhere".
- The reply is generic: `ReplyContentType.MockedWrites` and `TurnReply.MockedWrites` are `ReplyContentType.Data`
  (`TurnDataContent`) and `TurnReply.Data` (opaque strings in order); `Mcp.Hosting` imports nothing of apps, and
  the apps server reads the writes with `AppAsks.MockedWritesIn` (a chunk that is no list says none). Deploy note
  above holds with `Data` in place of `MockedWrites`.
- A run of no action now ends exit 127 mocked and is said back with `exitCode` (`AppAskWrite.ExitCode`, every
  run's), `ACheckAsksRunOfNoAction_EndsExit127AsTheRealRunWould_AndIsSentBackSo`; the summary line adds `(exit N)`
  where N is not 0. A copy is judged by the real transfer, as a move.
- Review pass B: `AppAskWrite` is `AppWriteEntry` (`Mocked` a stamped `bool?`, set by `AppWriteEntry.Of` and by
  `AppAsks.MockedWritesIn`); `AppAskWrite.Copy` is `AppCalls.Operations.Copy`, outside `Operations.Writes` since
  `AppWrite` plans every write it does not name as a run. `MockedWrites.OptionsKey`/`ContextKey` are one `Key`.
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
