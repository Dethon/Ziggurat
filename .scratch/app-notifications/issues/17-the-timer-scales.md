# 17: The timer stays fair and fast, and scripts decide without the assistant

**What to build:** Background scripts are short and decide by rules of their own. A slow one costs mostly itself and its
own household. An operator can see on the dashboard how the timer is keeping up. `./check` says how long a
script takes, and refuses to pass one that takes too long.

**Why:** The user asked on 2026-12-01 whether the timer scales. One script at a time with 30 seconds each means ten
slow ones fill five minutes, most of it spent waiting rather than computing. Nothing limited a stuck script but its
own run, households took turns whatever each turn cost, and a delay was only logged once it passed a whole interval.

**Decided by the user (2026-12-01):**

- "A notification must always be triggered by something deterministic, not an ai turn."
- A run has 5 seconds, not 30.
- `./check` holds each run to that limit: a warning close to it, a failure past it.
- A script that keeps running out of time runs less often. Run times and delays go on the dashboard.
- Households share the runner's time rather than turns.
- Each run stays one person's, not one for a whole app. One run would send what it read as one person to the
  rest, and would save little, since an app stays in one household.
- Running several scripts at once, in several runners, waits until the dashboard shows the need.

**My choices, not confirmed one by one:** what counts as close (4 of the 5 seconds), 3 seconds for each call, how a slow
script is slowed, what ends that and that an outage does not count towards it, and that pages keep `apps.ask`.

**Blocked by:** 16: An app's notifications go through WebChat

**Blocks:** 15

**Status:** ready-for-agent

## The design

- **No assistant in a script.** A script has no `apps.ask`, and the call is refused like any unknown one. Everything
  that only served a background ask goes: its part of the ask code, and the agent's refusal of changes
  (`AppTurn.Background`, `ConversationContext.ChangesNothing`, `ChangesFiles`, `FileSystemOperation.Changes`). Pages
  keep `apps.ask`. The skill says that code decides when to notify, on a page too: a page's code cannot be
  held to that.
- **The limit** is the apps server's `Background:Deadline`, 5 s, counted by the launcher from when the script is sent to
  its ready process, and including every wait. The launcher's own 30 s stays as a backstop.
- **Every call has 3 s** (`Background:CallTimeout`, a fetch with its redirects included), after which the script is
  refused `timeout`. A read may otherwise wait 30 s, which a script with 5 could never catch. So a service that has
  stopped answering is an error the script can handle, and no more.
- **How long a run took** is the launcher's word (`ms` in its `end`), so a slow start is not the script's.
- **The check** reports each run's time beside the limit. From 4/5 of it, a warning is given and the check still
  passes. A run that reaches the limit is ended and fails the check, and the summary says by what limit, and names the calls
  it was still waiting on, so a script that was not the slow part is not "fixed".
- **Slowing a script that keeps running out of time**, for each app and person:
  - From the second run in a row that ends as `deadline`, the wait doubles each time, up to a day, the longest interval
    an app may ask for.
  - **One that lost half a call's time or more to one call with no answer (1.5 of its 3 s) does not count**, whether the call's time or the
    run's ended it: what it asked was not answering, and an outage
    must not leave its alerts slowed when it is over. A run whose calls were all answered in time, however slowly,
    counts. So does one whose call only waited behind others of its own.
    A device whose push took all of its 2 s is a service that did not answer, so that run doesn't count either. A dead site can therefore go on costing its app's runs, which sharing time keeps mostly to its household.
  - A run that ends as `done`, or another served commit, puts it back. Any other end changes nothing.
  - It is kept in memory, as its times are, so a restart puts it back too.
- **Sharing time**: the next run is from the household that has used the least of the runner's time, longest waiting
  first within it. A run costs what it held the runner for. A household that was idle has saved nothing up, so it
  can't block the rest, and owes at most what its own last run took. One not seen before goes after at most one
  more run. All are level again once nothing is waiting, what came due meanwhile included. A check's runs still go first and are charged to nobody.
- **Metrics**: each timer run that ran publishes a `BackgroundRunEvent`: the app (slug and id), the time it held the
  runner, how late it started, and how it ended. It never says whose run it was or what was read. A **Background** page shows
  the runs, the share of the runner's time used, run time, delay and time-outs, by app, household or ending.

## Acceptance criteria

- [ ] A script has no `apps.ask`, and a call by that name is refused. Nothing that only served background asks
      remains, and the agent's files are as they were before this branch
- [ ] A run is ended at 5 seconds, its waits included, and each call is refused after 3, in time for the script to handle it.
      Both are the shipped settings, and the skill's numbers are held to them
- [ ] `./check` and its report give each run's time and the limit. A run from 4/5 of the limit is warned about and
      passes, and one that reaches it fails with the limit and the calls it was waiting on named. A slow start counts for neither
- [ ] From the second time-out in a row, the wait doubles up to a day. `done`, a new commit or a restart puts it
      back, and no other end does. A time-out that lost half a call's time or more to one unanswered call counts for nothing. One person's slow
      runs slow nobody else's
- [ ] With one household's runs slow and another's quick, each household with runs waiting gets an equal share of time. A household that was idle doesn't
      take over and owes at most its own last run's time, and one not seen before waits for no more than one run
- [ ] Each run that ran publishes one event for its household, with nothing about the person or what it read. A run that
      never ran or was judged to be none publishes nothing
- [ ] The Background page shows runs, time used, run time, delay and time-outs, grouped and live, for the household picked, like the other pages
- [ ] The skill says that code decides when to notify, what the limit counts, how to stay under it and what happens to a script that
      keeps running out of time. Its example takes a small part of the limit
- [ ] Ticket 01's thousands of rounds are run again, since the launcher changes, and the full suite passes
- [ ] The spec, rules, deploy and rollback steps and PR say the same. The warning about rolling back the agent alone goes
      with what it was about
