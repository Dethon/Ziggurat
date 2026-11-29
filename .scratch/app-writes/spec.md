# Built apps that write

Status: ready-for-agent

## Problem Statement

A built app can show the household anything its building agent can read, and since app asks it can
ask that agent to think. It cannot do anything. A "lights" app can show which lamps are on but not
turn one off; a "bedtime" app can show tomorrow's alarms but not set one; a "chores" app can list a
schedule but not create the weekly reminder. The person has to leave the app, open a chat and ask
the agent to do what a button would have done. The app-spaces spec deferred this
("Built apps that write"), and the app-asks spec allowed writes only through tools that never ask,
never leaving a schedule or a watch.

There is also no safe way for the building agent to try an app that writes. `./check` opens the
preview as the turn's person, so every button an assertion pressed would really switch a light, ring
a satellite or create a schedule, again for every viewport.

## Solution

A built app may write to the household, as its viewer, through the same agent-side bridge it reads
through. Its manifest declares **`writes`**: path patterns naming exactly which files it may create,
edit, remove or move and which action files it may run (`/ha/light.*/turn_*`, `/timers`,
`/schedules/jonas/**`). The client library gains `apps.create`, `apps.edit`, `apps.remove`,
`apps.move` and `apps.run`, each answered with the file tool's own result shape. While an app is
shared as an app space, an owner approves its `writes` as they approve its `reads`, and a publish
asking for more says what waits on an owner.

A page's direct write may leave something a later turn acts on: a schedule or watch it writes fires
as the viewer, on a delegation the agent signs for that write. An ask still may not (the 2026-11-26
rule is unchanged for model-made calls).

During `./check`, every write is a **validated no-op**: the agent judges it exactly as it would a real
one (grant, whitelist, arguments, the target being there) and then does nothing, answering the
tool's success shape marked `mocked: true`. The check report and its summary list every mocked and
every refused write. A check's asks get the same treatment for their filesystem writes and
action-file runs. Outside a check, the author's own preview writes for real.

## User Stories

### The person using an app

1. As a household member, I want to press a button in a built app and have the light turn off, so that the app does what it shows.
2. As a household member, I want an app to set an alarm on the home's alarms calendar for me, so that I can plan my morning from one page.
3. As a household member, I want an app to start a countdown timer on a satellite, so that a kitchen app can time the oven.
4. As a household member, I want an app to cancel or dismiss a timer, so that the same app can stop what it started.
5. As a household member, I want an app to create a schedule that later runs as me, so that a chores app can set up my weekly reminder.
6. As a household member, I want a schedule an app created to deliver where my household's unprompted fires go, so that it reaches me even though the app is no chat channel.
7. As a household member, I want an app to create a home watch that fires back to me, so that a "tell me when the door opens" app works.
8. As a household member, I want an app to edit a file in a mount it was granted (a shopping list in my vault), so that list apps keep their data where I already keep it.
9. As a household member, I want an app's write to act as me, so that what it changes is what I could change myself.
10. As a household member, I want an app's write refused where the agent itself would have to ask me, so that an app never gets what a chat turn would need my approval for.
11. As a household member, I want a refused write to come back with the tools' envelope (code, message, hint), so that the app can show me why.
12. As a household member, I want a write that failed in my browser reported to the app's errors, so that the author's agent can fix it.
13. As a household member, I want a disabled member or a suspended household to write nothing, so that the household's standing holds for apps as it does for turns.
14. As a household member, I want a looping or broken app stopped after a bounded number of writes a minute, so that a bug cannot flood my lights or schedules.

### The owner sharing an app

15. As an owner, I want to see exactly which paths and actions an app writes before sharing it, so that I know a lights app cannot unlock the door.
16. As an owner, I want an app's writes approved separately from its reads, origins and ask servers, so that I approve what I understand.
17. As an owner, I want a shared app granted only the writes I approved, for every viewer and its author too, so that a later publish cannot widen what it does.
18. As an owner, I want the spaces page to show the writes a later publish asks beyond my approval, so that I can approve them by saving the space again.
19. As an owner, I want an approval to cover a pattern only as written, so that approving `/ha/light.kitchen/turn_on` never approves `/ha/light.*/turn_on`.
20. As an owner, I want two owners' approvals saved at once to merge per item, as every spaces save does, so that neither loses the other's change.

### The author

21. As an app's author, I want my own preview to write for real when I use it in my browser, so that I can try the app before publishing.
22. As an app's author, I want my published app to write with its whole manifest while it is not shared, so that a private app needs nobody's approval.
23. As an app's author, I want `./publish` to tell my agent which writes wait on an owner, so that I know why a shared app's button is refused.

### The building agent

24. As the building agent, I want to declare `writes` in `app.json` as path patterns in the glob syntax I already use, so that I have nothing new to learn.
25. As the building agent, I want a manifest with a malformed write pattern refused with the rule's words, so that I fix it at once.
26. As the building agent, I want a pattern under `/apps` refused, so that an app never changes apps.
27. As the building agent, I want a pattern whose mount point is a wildcard refused, so that every grant names the mount it writes.
28. As the building agent, I want `apps.create`, `apps.edit`, `apps.remove`, `apps.move` and `apps.run` to take the file tools' own arguments by their own names, so that what I learned with tools is how I write app code.
29. As the building agent, I want each write answered in the tool's own result shape, so that app code reads the answer as I read a tool's.
30. As the building agent, I want `apps.run` to take an action file's path and its argument words, never a command line, so that nothing an app sends is read by a shell.
31. As the building agent, I want a move allowed only where both ends match a write pattern, so that an app cannot move a file out of what it may touch.
32. As the building agent, I want the `apps` skill to teach writes, their grant and how a check treats them, so that I build writing apps right the first time.

### Checking an app that writes

33. As the building agent, I want every write during `./check` mocked, so that testing an app never switches a light, rings a satellite or creates a schedule.
34. As the building agent, I want a mocked write judged as a real one would be (grant, whitelist, arguments, the target there), so that a check still shows me a write that would be refused.
35. As the building agent, I want an edit's old text matched against the file as it is, so that a mocked edit that would not apply is refused as the tool would refuse it.
36. As the building agent, I want an action run mocked only where the action file exists, so that a misspelt service shows up in the check.
37. As the building agent, I want a mocked write to answer the tool's success shape with `mocked: true`, so that the app's code takes its success path in the check.
38. As the building agent, I want every mocked write in `report.json` and a line each in the check's summary (operation, path, words), so that I can see what each button would have done.
39. As the building agent, I want every refused write as its own report entry and summary line, not a failed request, so that I can tell a correctly shown refusal from a broken page.
40. As the building agent, I want assertion files to see the writes the page made so far in the check, so that an assertion can say "pressing Off ran turn_off on the kitchen light".
41. As the building agent, I want a check's ask to mock its filesystem writes and action runs too, so that an app that asks the agent to act is also safe to check.
42. As the building agent, I want the writes a check's ask mocked to come back on the preview's answer and into the report, so that I see what the model would have done.
43. As the building agent, I want a check's ask refused a command line that is no bare action, so that nothing runs for real behind the mock.
44. As the building agent, I want a check's mocked writes counted by the same rate, per viewport, so that a check shows me an app that writes too often, and the same page the same at every size.

### Security

45. As a household member, I want app code never to write outside its granted patterns, so that a glucose app cannot edit my vault.
46. As a household member, I want the decision to mock taken by the agent from the check's own proof, never from anything the page says, so that no page can make its real writes look mocked or its checks real.
47. As a household member, I want a page's writes to run only from a page of the app's own origin, so that a sibling app cannot write through another's session.
48. As a household member, I want a member's runtime write errors reduced, as their read errors are, so that a shared app's error reports carry none of my data to its author.
49. As a household member, I want an ask's model-made calls still refused a schedule, a watch or a login, so that an app's text never runs later as a full turn of me.

## Implementation Decisions

### The grant

- `AppManifest` gains **`writes`**: absolute virtual path patterns in `fs_glob`'s syntax. Judged on
  every way in (create, overwrite, edit), as every field is. A pattern starts with `/`, its first
  segment is a literal mount point (no wildcard), it has no `.` or `..` segment, and it is not under
  `/apps`. A pattern naming a mount point alone (`/timers`) covers everything under it.
- `AppReach` gains `Writes`. `Within` and `Beyond` compare patterns as exact strings, like every
  other entry: an approval covers the pattern it names and nothing a broader or narrower pattern
  would match. `Problems` judges approved patterns by the manifest's rule.
- The household's `spaces` section carries the approved `writes` on `HouseholdSpace.Approved`. Older
  strict section readers refuse the new field, so a rollback needs the field removed or the accounts
  backup restored (as for `apps` and `asks`).
- `./publish` names writes beyond the approval among what waits on an owner, read after the
  household lock, as it does reads, origins and servers.
- The owners' spaces page shows an app's writes with its reads, origins and ask servers, approves
  them by saving the space, and merges two owners' saves per item.

### The wire

- `AppReads` is renamed for what it now carries, or widened in place, but stays one wire for the
  three ends (library, apps server, agent route). Its operations split into **reads** (unchanged)
  and **writes**: `create`, `edit`, `remove`, `move`, `run`. The comment's "every operation is a
  read" invariant goes, and the forwarded scope carries the origin's writes beside its reads.
- `create`, `edit`, `remove` and `move` take the text create, text edit, remove and move tools'
  own arguments by their own names. `run` takes `{ path, args }`: the action file's virtual path
  and its words as a JSON array of strings, rendered for the mount as one bare action (the bridge's
  own rendering), never a command line, never through a sandbox.
- **`POST /_vfs/<write>` on the origin** is settled as a read is (page of that origin alone, viewer
  before app, the one 404), forwarded with the origin's own manifest's writes (the served commit's
  when published; the tree's on the preview; Within the approval while shared), and answered
  `no-store`. Past `Writes:PerSessionPerMinute` (appsettings, per app session) it is 429
  `rate_limited` (retryable: the minute frees it; `quota_exceeded` until smoke pass 23) naming the limit, before forwarding. A check's session counts too, each viewport
  apart (smoke pass 23: one budget across viewports made the second size look rate-limited).

### The agent's write

- A sibling of `AppRead` over the same `VfsCall`, making each write the file tool's own call
  (create/edit/remove/move) or the bridge's action call (`run`), so the result shapes are the
  tools'. Refused with `permission_denied`: an operation that is no write, a path no pattern covers
  (a move's both ends), a tool the agent is not offered or whose whitelist would ask. A malformed
  argument is `invalid_argument`, a missing mount while a household server is offline
  `transient_dependency`, as for reads. The household's standing and the read registry are the
  read's, reused.
- **A page's write may leave a later turn.** The agent tells a page's write from an ask's call by
  whether the call is a turn's: a page write belongs to no conversation, an ask's calls to its app
  turn's. `DelegatedWrites.MayBeLeftBy` refuses only the latter, so a schedule or watch a page writes
  is signed a delegation as the viewer on the building agent, and fires as the viewer.
- A page write's context names no channel to answer on, so a schedule or watch it leaves that names
  no delivery is delivered where an unprompted fire's default goes (`DeliverySettings`), never to the
  `apps` channel.

### The mock

- **The agent decides it**, from the check's call token (`CheckCallVerifier`), never from anything
  the page or the apps server's request body says. A write admitted on a viewer's `apps` assertion
  is always real.
- A mocked write runs every judgment a real one does, then changes nothing:
  - grant, offered tool and whitelist, argument shape, as above;
  - `create`: the path resolves on a mount that authors text, and without `overwrite` nothing is
    there yet;
  - `edit`: the file is read and the edits applied in memory by the matching the mount's own edit uses
    (its declared `editMatching`: the disk's, or the first occurrence for a rendered record such as a
    schedule or a watch), so an old text is refused exactly where the mount's edit would refuse it;
  - `remove`: something is there; `move`: as the real move is — within one mount the mount's own move (the
    source is there), across two the transfer's (the source may leave its mount, nothing is at the
    destination unless it overwrites, the source is there to remove);
  - `run`: answered as the real run would end — an action file at the path ends 0 with empty output;
    none there, or a file there that is no action, ends 127 with a stderr naming it missing and the
    directory's action files, in the wording the catalogs share (`BareAction.NotFound`). The mock cannot
    know a catalog's own words (Home Assistant's differ), only how such a run ends.
  It does not judge what only the mount can read: a file's content (a `schedule.json`'s fields) or an
  action's words. The report shows both so the agent can read them.
- A mocked write answers the tool's success shape with **`mocked: true`** (a run: exit code 0, empty
  output, or 127 as above). Later reads in the same check see the data as it was; no overlay.
- **A check's ask** mocks its file tools' writes and action runs the same way, in the agent's tool
  pipeline keyed on the app turn's check token carried on the turn's options (never ambient state).
  A command line that is no bare action is refused in a check's ask. Other MCP tools run as today.
  On the preview, the ask's answer carries the writes it mocked (operation, path, words), as it
  carries `reply` and `failure`.

### The check's report

- `report.json` gains **`writes`**, one entry per write the page made in each viewport: operation,
  path (a move's both), words, a run's exit code, and either `mocked: true` or the envelope's code and
  message. A
  refused write (422 with the tools' envelope) is such an entry, not a failed request, and its
  console line is dropped. A check's ask's mocked writes are listed under that ask.
- `AppActions.CheckSummary` gains a line each: `mocked write: <operation> <path> [words]` and
  `refused write: <code>: <message>`, capped and clipped as the other lines are. Neither changes the
  exit code.
- During a check, an assertion file's `await apps.writes()` answers its viewport's `writes` and
  `askWrites` so far, as the report lists them, read off the apps server's own record once every
  write the page has sent is answered, so it sees what a press wrote. The library keeps no writes.

### Runtime errors

- A failed write is reported by the library as kind `write` (operation, path, the envelope's code,
  message and hint). A member's report is reduced to the operation, the mount point and the code.
  A check's report is kept nowhere, as now.

### The skill

- The `apps` skill teaches `writes` and its pattern rule, the five library calls and their answers,
  `mocked: true` and `await apps.writes()` in checks, that schedules and watches written by the page fire as
  the viewer while an ask cannot leave one, and the per-minute bound. `AppsSkillTests` holds every
  new name and the shipped limit to the code.

## Testing Decisions

A good test drives a service through the surface its callers use (MCP tool calls and HTTP requests
against a real in-process host, a real browser for the client) and asserts what a caller sees:
answers, envelopes, what the mount now holds, report entries. It never inspects an internal type.
Every test talks to `FakeOpenRouter`; no tier spends money. Four existing seams, highest first:

1. **The agent's app route over the wire**, as a viewer, against in-process MCP servers: a page
   creates a timer, runs an HA action and creates a schedule for real; the schedule carries a
   delegation as the viewer and fires as them, delivered to the default channels; a path no pattern
   covers, a move with one end outside, a whitelisted-to-ask tool and a non-write operation are each
   refused with the envelope; under a check token every write answers `mocked: true` and leaves the
   mount unchanged, while a mocked edit with unmatched old text, a create over an existing file and a
   run of a missing action are refused. Prior art: `AppReadsApiTests`, `VfsBridgeOverTheWireTests`.
2. **The apps server, in process**: manifest `writes` parse cases (wildcard mount point, `/apps`,
   `..`); `/_vfs/<write>` settled and forwarded with the served manifest's writes, narrowed to the
   approval while shared; the per-session rate's 429; `./publish` naming writes that wait on an
   owner; a check in real Chromium whose page writes, with the `writes` report entries, summary lines
   and `await apps.writes()` seen by an assertion; runtime write errors reduced for a member. Prior art:
   `AppsReadsTests`, `AppsPublishingTests`, `AppChecksTests`, `AppsRuntimeErrorsTests`,
   `AppManifestTests`, `AppReachTests`.
3. **A check's ask turn**: its file writes and action runs come back mocked and nothing changes;
   a non-bare exec is refused; the same ask outside a check writes for real (never a schedule or
   watch); the preview's answer carries the mocked writes. Prior art: `AppTurnAgentTests`,
   `ToolApprovalChatClientTests`.
4. **Owner spaces admin**: approving writes, showing what a publish asks beyond them, merging two
   owners' saves per item. Prior art: `HouseholdSpacesAdminTests`.

Plus `AppsSkillTests` for every new name, and `DelegatedWritesTests` for the page-write versus
ask-call distinction.

## Out of Scope

- Copy and blob writes; binary uploads from a page.
- A dry-run protocol in the mounts, so a mock could judge a file's content or an action's words.
- An overlay that lets a check's later reads see its mocked writes.
- A daily write cap per app, or an owner-set write limit.
- Mocking MCP tools other than the file tools in a check's ask.
- Writes from a page that require approval, and any approval UI inside an app.
- Asks leaving schedules, watches or logins.
- Writes to `/apps` from an app (publishing, rolling back or editing apps).
- Sandbox commands from an app.

## Further Notes

- This reverses the app-spaces spec's "Built apps that write" and the app-asks spec's "No
  `apps.write`". The reads, sign-in, sharing, asks and checks are reused unchanged.
- Grilled with the user on 2026-11-28: direct writes may leave schedules and watches, asks may not;
  path patterns rather than mount points; the mock is a validated no-op; a check's asks mock their
  file writes and action runs; the author's preview writes for real; a per-session rate is the one
  bound.
- jonas and nabu whitelist `domain__filesystem*`, so in practice every granted write runs unasked;
  the whitelist check matters for registered agents and narrower templates.
- Deploy: rebuild base-sdk first, then accounts, agent, mcp-apps and webui (the spaces page).
