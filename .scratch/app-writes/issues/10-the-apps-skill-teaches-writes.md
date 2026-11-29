# 10: The apps skill teaches writes

**What to build:** The building agent builds writing apps right the first time. The `apps` skill teaches `writes` and its pattern rule; the five library calls and their answers; that `./check` mocks every write (`mocked: true`, the report's `writes`, `apps.writes` for assertions) and a check's asks mock theirs; that schedules and watches a page writes fire as the viewer while an ask cannot leave one; that the author's preview writes for real; and the per-minute bound. See spec "The skill".

**Blocked by:** 02, 03, 04, 05, 06, 07, 08, 09

**Status:** done

- [x] `AppsSkillTests` holds every new name the skill teaches (manifest field, library calls, answer keys, report keys, error kind) to the code, and the per-minute limit it states to the shipped setting.
- [x] The skill stays within its token budget.

## Comments

**Done (2026-11-28).**

- **The skill**: "Writing the household" rewritten as a contract: the `writes` field and its rule (glob patterns matched case-sensitively, a slash and a literal mount first, never `/apps`, a mount alone covers its subtree), `/schedules/<agentId>/**` (your own directory) and `/watchers/**` for schedules and watches, a covered directory going whole; the five calls (`content` a string, `JSON.stringify` for `timer.json`/`schedule.json` pointing at their skills; an edit's `{oldString, newString, replaceAll}`; a move's two covered ends; `run` → `{stdout, stderr, exitCode}`, a failing action an answer), the 64 KiB body; writes real on the preview too, a check's alone mocked; a page's schedule or watch firing as the viewer to the household's default delivery when naming none; `apps.ReadError` with `operation`; `quota_exceeded` past 30 writes a minute in one session. Checking: `writes`/`askWrites` in report.json, a write's entry fields and an ask's, the `mocked write:`/`refused write:` lines, every check write mocked (`mocked: true`), `apps.writes` read on `apps`, a check's asks mocking file writes and bare runs and refusing any other command. Errors: kind `write`, its `write` key, a member's reduced write mounts. The read paragraph's "only unasked" sentence now covers writes too, so the writes section does not repeat it; Publishing's approved-patterns sentence (05) stands; the asks section's "an ask cannot leave a schedule or watch" stands, so the writes section adds no second copy.
- **Pattern spelled `/schedules/<agentId>/**`, not the brief's `/schedules/jonas/**`**: a household's agent id need not be `jonas` (numbered ids, other templates), and the scheduling skill spells it `<agentId>`. The test substitutes `jonas` to judge it.
- **`mockedWrites` is not named**: page code never reads it (the preview's answer carries it for the check), the agent reads the report's `askWrites`. `AChecksWrites_AreNamedAsTheReportListsThem_AndTheSummaryPrintsThem` asserts the body never contains `AppAsks.MockedWritesField`, and the ask-call test's comment says so. `copy` gets no word (only an ask makes one; its summary line names it).
- **Tests** (`AppsSkillTests`, 8 red first): the export test takes `apps.writes` beside the exports, held to `get writes()` in `CheckLibrary`; the `"writes"` example parses with the worked manifest and every taught `/**` pattern is `IsWritePattern`; the schedules and watches patterns cover an entry and its file by `AppWrite.Covers` (now internal); each write call's arguments are the library's in order and its options names `AppWrite` reads; an edit's keys are `AppArguments`', a run's answer `BridgeActionResult`'s; the limit sentence is the shipped `Writes:PerSessionPerMinute`, `quota_exceeded` `AppReads.WritesCapped`'s code, 64 KiB `AppPages.MaxArgumentBytes` (now internal); the write entry bullet is exactly `CheckWrite` ∪ `CheckAskWrites`' fields, `writes`/`askWrites` on the report.json bullet, both summary lines as `AppActions` prints them; every `AppErrors.Kinds.All` taught in the errors paragraph.
- **Budget**: body 2790/2800 → 3118/3120 (trimming the duplicated approval and viewer clauses and the report parentheticals recovered about 27 tokens of the ~350 added); the asks section's schedule-or-watch clause is scoped to an ask, so it no longer reads as a page's rule; reason in the header.
- Review pass B: `AppWrite.Covers` is private again; the taught patterns are held by driving `AppWrite.RunAsync`
  over an empty registry. The 64 KiB sentence binds to `AppCalls.MaxArgumentBytes`; each taught read or write
  option is held by its call refusing it by name when it is no value (no source scans); an edit's keys bind to
  `AppCalls.Arguments`; the entry bullet to `AppWriteEntry` and `CheckAskWrites`.
- Review pass E (2026-11-29): the checking paragraph teaches `await apps.writes()` (this viewport's `{ writes,
  askWrites }` so far) in place of the `apps.writes` getter; body 3120/3120. `AppsSkillTests` holds the member to
  `AppChecks.WritesMember` (the module exports no `writes`) and that the skill names it called and awaited. The
  skill eval was not rerun for the new wording.

**Smoke pass 23 fixes (2026-11-29), D3 and delivery (O2).**

- **No overlay (D3)**: Checking now says a check's writes are made nowhere "so later reads and writes see the
  household unchanged (no file it created)", beside `await apps.writes()`; Notes had spent ~6 checks on create then
  edit/move/remove of the same file and bent its app around it, and Lights read back its mocked watch.
- **Delivery**: "to the household's default delivery unless it names one" became "answering in a new chat of theirs
  (not here) unless it names a `deliverTo`": two builds told the person a page's reminder or watch "comes back to this
  chat" / "on the channel you ask from" (the watches' skills' rule for a request), where a page's fire lands in a new
  WebChat topic (`Domain/delivery.json`, `signalr`). "only a check's are mocked" left Writing (Checking says it).
- **Budget**: 3119/3120, paid for by the errors paragraph ("failed reads, writes and asks itself; one the app
  swallows never arrives") and its "Read it, fix the cause, check, publish." line; `Exit 1:`. No taught name lost.
- **Tests** (red first): `AppsSkillTests.WhereAPagesScheduleOrWatchAnswers_IsTheShippedDefaultDelivery` (the sentence,
  held to the shipped `delivery.json` default being `signalr`) and `AChecksWrites_AreTaughtToLeaveTheHouseholdAsItWas`;
  snapshot `Tests/Snapshots/skill.apps.md` regenerated. The skill eval was not rerun for the new wording.
