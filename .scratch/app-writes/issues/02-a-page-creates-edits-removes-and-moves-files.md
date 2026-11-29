# 02: A page creates, edits, removes and moves files

**What to build:** The other four writes, so a page can do what the file tools do: `apps.create` (a countdown timer as `/timers/<id>/timer.json`, a note in a granted vault path), `apps.edit`, `apps.remove` (cancelling a timer) and `apps.move`. Each takes the matching file tool's own arguments by their own names and answers in that tool's result shape. A move is allowed only where both ends match a write pattern. See spec "The wire" and "The agent's write".

**Blocked by:** 01

**Status:** done

- [x] `POST /_vfs/create|edit|remove|move` forwarded and answered as `run` is.
- [x] Over the wire as a viewer: a page creates a timer that then lists under `/timers` and rings for the viewer; an edit, a remove and a move each change the mount as the tool call would.
- [x] Each answer is the tool's own result shape.
- [x] A move with either end outside every pattern is refused `permission_denied`, and both ends stay as they were.
- [x] Argument errors are `invalid_argument`, named as the tool names them.
- [x] The client library exposes `apps.create`, `apps.edit`, `apps.remove`, `apps.move`.

## Comments

**Done (2026-11-28).** What 03-10 build on:

- **The wire**: `AppReads.Operations.Create`/`Edit`/`Remove`/`Move` (`"create"`, `"edit"`, `"remove"`, `"move"`), and `Operations.Writes` is `[Create, Edit, Remove, Move, Run]`. Everything keyed on `Writes.Contains` (the apps server's forward, its "written" wording, the library's not-reported list, 04's rate limit) took them with no change of its own. Their arguments are the tools' own names: create `filePath`, `content`, `overwrite` (default false), `createDirectories` (default true); edit `filePath`, `edits` (`[{ oldString, newString, replaceAll }]`); remove `path`; move `sourcePath`, `destinationPath`, `overwrite`, `createDirectories`. `AppReadsApiTests.AnOperationThatIsNoRead_…` now lists `text_create`, `text_edit`, `delete`, `copy`, `exec`, `write`.
- **`content` is a string, never coerced.** The model's tool takes structured JSON and writes its text; a page's write does not, and the library does not stringify it either, so `apps.create('/timers/pasta/timer.json', JSON.stringify({ durationSeconds: 300 }))`. 10's skill should show that for `timer.json` and `schedule.json`. An empty `edits` list is left to the tool to refuse.
- **`AppWrite` is shaped like `AppRead`.** `Plan(operation, arguments)` gives `Planned(Paths, Run)`, and `RunAsync` judges in one order before anything runs: the operation, then the arguments, which must be of the tool's types (`invalid_argument` names the argument). Next comes path hygiene on every path: absolute, at least two segments, none empty, `.` or `..`, no backslash or control character, and for a run the last segment a `BareAction.IsName`. Then coverage on every path (`permission_denied` naming the first uncovered one, so a move needs both ends), then `Unmounted` on every path, then **the `byCheck` branch, still a refusal** ("A check writes nothing, so this <operation> of <paths> was not made."), then `Run`. 06 replaces that one branch. For the file writes it needs a judge-without-running: the gate `VfsCall.ToolAsync` applies (served, offered, unasked), plus create-without-overwrite finds nothing there, edit applies in memory, remove finds something, and move finds its source. None of that exists yet.
- **`VfsCall.ToolAsync(IReadOnlyList<string> paths, …)`** gates every path the call touches on being served. The single-path overload delegates to it. This closed a real hole: the move tool resolves its destination on the whole registry, which includes mounts the bridge never serves (a sandbox's shell disk). Without the gate, a page moved a vault file onto it (`AMoveOntoAMountTheBridgeDoesNotServe_IsNotFound_AndNothingMoves`, which is red without the gate). The tools' offered/whitelist gate is per tool: `text_create`, `text_edit`, `remove`, `move`.
- **A covered directory goes whole.** `/notes/lists/*` covers `/notes/lists/old`, so removing or moving it takes everything beneath, which the glob alone would not match. The timers cancel depends on this (remove `/timers/<id>`). 05's spaces page should say so beside an approved pattern.
- **Timers over the wire**: a page creates `/timers/<id>/timer.json` with no target. It lists through the app's own `glob`. It rings once due on the viewer's own channels, naming the viewer's `Account`, through the real `TimerFileSystem` and `TimerFireService` on an `ArmedClock`. Removing `/timers/<id>` cancels it (`AppWritesApiTests.APageCreatesATimer_ThatListsAndRingsForTheViewer_AndARemoveCancelsIt`). A targeted (satellite) timer was not tried: it needs a voice hub.
- **Library**: `apps.create(filePath, content, options = {})`, `apps.edit(filePath, edits)`, `apps.remove(path)`, `apps.move(sourcePath, destinationPath, options = {})`, each exported by the module. Options are spread first, so the named arguments win. A refusal is `ReadError`, with `operation`, and `path` set to the move's **source**. 09's `write` report should carry a move's destination too. It is not posted to `/_errors`, as for `run`.
- **Checks**: a check's refused file write is today a `refusedReads` entry, as a run is (07 splits writes out).
- **03**: the timers and schedules mounts both send a create aimed at an entry's directory (`/timers/pasta`, `/schedules/jonas/<id>`) to the one file it holds, so `/timers/*` or `/schedules/jonas/*` is enough to create one. Editing `schedule.json` (`/schedules/jonas/<id>/schedule.json`) needs `/schedules/jonas/**`, which is the pattern to teach. Delegation of a page's schedule write was neither changed nor tested here.
- **Size**: the origin's 64 KiB body limit bounds a create's `content` and an edit's `edits`. 10's skill should say so.
- **Not shown**: a satellite-targeted timer; a page's schedule or watch write (03's, by instruction); a tool-level refusal of a write (a create over an existing file answers the tool's own envelope, untested here).
- **Fixtures**, in `Tests/Integration/Fixtures/AppReadsAgent.cs`: `TimersServer.StartAsync(households)` (in-memory store, fire loop on its own clock, `Rung`, `AdvanceUntilRungAsync`). `TextFileServer.StartAsync(name, files, shell: true)` publishes the mount with `ShellReach.Contained`, which the bridge does not serve. `AgentHouseholds.SettingsAsync` now answers the stored settings (the timers mount reads the zone) instead of throwing.
- **Skill**: forced by `AppsSkillTests` (every export taught). One sentence in "Writing the household", and "a check's runs" became "a check's writes". The body budget went from 2730 to 2800 with its reason (measured 2,792), and the snapshot was regenerated. Ticket 10 still rewrites it.
- Tests: `AppWritesApiTests` (lifecycle on a text mount, timers, the move's two ends, the unserved destination, malformed arguments per tool, whitelist and not-offered, a check's file writes), `AppsWritesTests.ACreateEditMoveAndRemoveOnTheAppsOrigin_…`, `AppsServingInABrowserTests.APublishedApp_WritesFilesThroughTheClientLibrary_…`.
- Review pass D: a satellite-targeted timer is shown, up to the voice server.
  `AppWritesApiTests.APagesTimerOnASatellite_RingsThereOnTheViewersHouseholdsVoiceServer`: created under
  `/timers/*/timer.json` with a `target`, validated against the household's satellites as it is armed (an unknown
  one is refused naming `kitchen-01`, nothing armed), and rung by the fire loop on the viewer's household's voice
  server, not on their channels. The voice server is faked at `IHouseholdVoices` (`TimersServer`'s
  `KitchenSatellites`); the relay and the hub are `RelayedCallsTests`' and the satellite's own. A timer carries no
  delegation: its owner is the call token's, as for any timer.
