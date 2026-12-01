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

**My choices, not confirmed one by one:** what counts as close (4 of the 5 seconds); 3 seconds for each call and 2 for
each device's push from a script; how a slow script is slowed and what ends that; that an outage does not count, and what
counts as one (1.5 seconds lost to one call with no answer, or a push that took all its time); that a household owes at most
what its own last run took when it comes back; and that pages keep `apps.ask`.

**Blocked by:** 16: An app's notifications go through WebChat

**Blocks:** 15

**Status:** done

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

- [x] A script has no `apps.ask`, and a call by that name is refused. Nothing that only served background asks
      remains, and the agent's files are as they were before this branch
- [x] A run is ended at 5 seconds, its waits included, and each call is refused after 3, in time for the script to handle it.
      Both are the shipped settings, and the skill's numbers are held to them
- [x] `./check` and its report give each run's time and the limit. A run from 4/5 of the limit is warned about and
      passes, and one that reaches it fails with the limit and the calls it was waiting on named. A slow start counts for neither
- [x] From the second time-out in a row, the wait doubles up to a day. `done`, a new commit or a restart puts it
      back, and no other end does. A time-out that lost half a call's time or more to one unanswered call counts for nothing. One person's slow
      runs slow nobody else's
- [x] With one household's runs slow and another's quick, each household with runs waiting gets an equal share of time. A household that was idle doesn't
      take over and owes at most its own last run's time, and one not seen before waits for no more than one run
- [x] Each run that ran publishes one event for its household, with nothing about the person or what it read. A run that
      never ran or was judged to be none publishes nothing
- [x] The Background page shows runs, time used, run time, delay and time-outs, grouped and live, for the household picked, like the other pages
- [x] The skill says that code decides when to notify, what the limit counts, how to stay under it and what happens to a script that
      keeps running out of time. Its example takes a small part of the limit
- [x] Ticket 01's thousands of rounds are run again, since the launcher changes, and the full suite passes
- [x] The spec, rules, deploy and rollback steps and PR say the same. The warning about rolling back the agent alone goes
      with what it was about

## Comments

**Built on 2026-12-01**: no assistant in a script (`08c340867`), the limits and the check's timing (`27b5e0357`), slowing and
sharing time (`a28971f8d`), the Background page (`44260c29b`), and the reviews' fixes (`76bd549fc`, `b886012af`,
`b55a25794`, `6698dbdb5`).

### What the reviews found

Two reviews read the code, the second after the first one's fixes. Between them they found 20 things. All are fixed but
one, where the design stayed and what was written about it was corrected:

- **A device whose push service hung made a script tell the others again at every run.** A push could take 15 s and the
  whole `notify` call had 3, so the script never learned that another device had been told, and its state was
  lost. A script's push now has 2 s, a page's still has 15, and **what any device's push came to is always said**.
- **A call's 3 s began when its turn came, not when it was made.** A script making more than four at once could
  run out of time before the last was refused.
- **An outage could still slow a script**: when the run's time ended before a call's did, or when pushes used it up.
- **Households were level again too soon**, before what had come due during the last run was looked for.
- **A run could go missing** from the pacing and the dashboard: one whose state or failure could not be kept, or that had a call
  fail as it ended.
- **The dashboard's figures** came from the page's own events, which outlive their window, and could briefly be shown for a window or
  grouping they were not read by. They now come from the server. Household grouping and a count of time-outs were missing.
- **Tests that depended on chance or the machine's speed**, and one that checked too early, are fixed.
- **Kept, with the claim corrected:** a household that comes back can owe what its own last run took. Its next run may then
  wait for several of another's quick ones. It was written as "no more than one run", which holds only for a
  household not seen before. That changed the criterion above, **so it is the user's to confirm**.

### Evidence

- **49 deliberate breaks of the new rules, each caught by a test.** Three got past the tests at first, and each led to a
  better test. A fourth changed nothing, since no app can ask for an interval longer than a day, so that code was removed.
- **6,060 isolation rounds on the final launcher, with no failure and no restart** (06:16 to 07:06). The image was built
  without a cache, and both runner files in it match the commit. For 20 of those minutes, 32 busy processes ran beside them.

  | What the script used up | Rounds | Ended for memory | Next script failed | Container restarts |
  |---|---|---|---|---|
  | Memory in workers | 1,000 | 1,000 | 0 | 0 |
  | Workers started without end | 1,000 | 1,000 | 0 | 0 |
  | WASM memory | 1,000 | 1,000 | 0 | 0 |
  | The JavaScript heap | 60 | 60 | 0 | 0 |
  | Typed arrays | 3,000 | 3,000 | 0 | 0 |

- **The skill's example ran for 387, 36, 50 and 27 ms** over four runs in the real runner, out of its 5 seconds.
- **The new tests, 10 rounds beside 32 busy cores: 424 passed in each.** Before that, 2 of 10 rounds failed. One was a race
  the second review had found. The other took the random key in a WebSocket's handshake for part of a token.
- **The full suite: 12,880 passed, 0 failed, 225 skipped, in 2:38** on `9151ff70d`, with nothing else running. All ten
  images were built by hand first and checked for this branch's code, and none was rebuilt. Only tests changed after they were built.
- **The Background page was opened with sample data** at 1280 and 390 pixels wide: no page errors and no sideways scrolling.
  Its place among the pages that must fit a phone is in the suite. **It has not been seen with real runs**, nor has any of this ticket on the smoke stack,
  which was not updated.

### Found by the full runs

Three runs before that one each had one failure. Neither cause was in this ticket's code:

- **A login's page load waited out its 30 seconds** (`RememberedLoginsBrowserTests`), in a run that was also building images. It had
  failed that way once on 2026-11-03. Firefox keeps its profile on the container's disk and waits for it to be written. Over 10 rounds beside image
  builds, the same test took up to 18 s with the profile on disk and up to 4 s in memory, where the test browser now keeps it
  (`caac6dda6`). With busy cores alone it took at most 5 s. The full 30-second wait never happened again, so this is the likely cause, not a
  proven one. The deployment's browser still keeps its profile on disk.
- **A notification that was shown was not listed** (`WebChatPushE2ETests`, in two runs). My first explanation, that the two kinds may be
  shown in either order, was true but not the cause. The tests asked `getNotifications()` again and again, from before the pushes
  had been handled. In 3 of 80 rounds beside busy cores one was never listed. The round whose log recorded it had Chromium saying it was displayed,
  and every push handled. It is now asked once, after every push is handled (`9151ff70d`), and 183 rounds of 183 passed;
  at the old rate that is about a 0.1% chance. Why Chromium forgot it was not proven. No code of WebChat's calls
  `getNotifications()` or closes one that has not been tapped.
