# 08: Many background scripts take turns fairly

**What to build:** However many apps and people there are, the poller runs their scripts one at a time and in a fair order. No household's backlog all goes ahead of another's, and a restart causes no burst. How late runs start is known. The real cost of a run is known before the 5-minute minimum is final. See the spec's "The timer" and "Limits".

**Blocked by:** 06: A background script reads the household and notifies while the app is closed

**Status:** done

- [x] Next runs for different apps and viewers are spread over their interval and stay spread after a restart.
- [x] Runs of one app and viewer never overlap. Ticks missed while a run was long, or while the server was busy or down, are not made up.
- [x] Due runs are taken one at a time, with households in turn. With one household's many slow scripts due, another's due script runs after at most one more of them. A viewer and app have at most one run waiting.
- [x] A waiting run is judged (session, access and the feature) when it starts, not when it became due. A busy answer from the runner leaves it waiting, and it does not count as a failed run.
- [x] How late runs start is measured with a mix of quick, slow and stuck scripts, and recorded under Comments beside the worst case (10 runs in 5 minutes at the 30-second deadline). A run that starts later than its whole interval is logged with the app's id alone.
- [x] A run's calls are counted and bounded, with a refusal naming the limit. The server also holds the deadline itself, so a runner that stops answering does not hold up the runs behind it for good.
- [x] Stopping the server ends its runs and saves nothing from them.
- [x] The cost of rebuilding a viewer's registry on each run is measured against in-process servers, with several viewers on the shortest interval. The method and figures go under Comments. If it costs too much, the minimum is raised everywhere it is stated and the user is told why.
- [x] Tests wait on conditions and the fake clock, never on real time passing.
- [x] The apps rules state the timer's contract.

## Comments

**Done 2026-11-30.** What later tickets build on:

- **`WaitingRuns`** holds the due runs and picks the next: the household whose last run was longest ago, then its
  longest-waiting run. `BackgroundPoller` looks for newly due runs before each one, and `Next` only looks, so a
  run that could not start keeps its place. 13's check has to go ahead of this list without stopping a run under way.
- **`BackgroundRuns.RunAsync` answers false only when none of the script ran** (`busy`, `unstarted`, `unreachable`).
  The poller then stops until the next poll, so a runner that is away is tried once a poll rather than once for
  each waiting run. A run made late can be followed closely by that person's next one, whose time is fixed.
- **`ScriptRunner` takes the server's clock.** It gives dialling 10 s and a run `Deadline` plus 15 s. A test that
  moves the clock while a run is under way sets a long `Deadline` (`Patient`). The launcher still stops it at 30 s.
- **Calls**: 200 a run (`Background:MaxCalls`). Past that each is refused `quota_exceeded` before the next message is
  read, so a script that keeps calling has one waiting at a time.

**How late runs start.** One measurement: 10 scripts of one household, all due at once, on this machine with the
real runner. Each time is from when the runner came back to when that script made its first call. The order came
from each script's own place in the interval, and these are not repeated runs.

| Order | Script | Started after |
|---|---|---|
| 1 | slow (5 s) | 0.0 s |
| 2 to 7 | six quick ones | 5.1 to 5.2 s |
| 8 | stuck, stopped at 30 s | 5.3 s |
| 9 | slow (5 s) | 35.3 s |
| 10 | stuck | 40.3 s |

A quick run takes well under 0.1 s, so stuck scripts make nearly all the lateness. At worst, when every script runs
to its 30 s limit, 10 fit in 5 minutes, and an 11th starts late by its whole interval and is logged. That count
leaves out starting and stopping each one. A poll also adds up to 15 s before a due run is noticed.

**What rebuilding a registry costs.** `ViewerRegistries.BuildAsync` and its disposal, with in-process MCP file servers.
After 20 warm-up builds, 5 people in turn, 20 rounds, one at a time (100 builds). CPU is the whole process's, so it
counts the servers' side too:

| Servers | Median | p95 | Longest | CPU for each build |
|---|---|---|---|---|
| 1 | 7 ms | 7 ms | 31 ms | 11 ms |
| 4 | 7 ms | 8 ms | 13 ms | 27 ms |
| 10 | 8 ms | 11 ms | 61 ms | 62 ms |

Each server adds about 5 to 6 ms of CPU, so 10 people every 5 minutes with 10 servers is about 0.6 s of CPU every
5 minutes. **The 5-minute minimum stays.** These servers are on the same machine and offer only file tools, so real
ones with more tools and a network in between will cost more; a deployment's own cost was not measured.

- **A flaw in 07's test relay was found and fixed here.** When the runner closed a connection, the relay aborted the
  server's side, which could throw away an `end` message the server had not read yet. The run counted as lost and
  saved nothing. One test failed once, and with every core busy **11 of 12 rounds failed and all had lost runs**.
  Aborting only a cut connection gave **0 of 12 with none lost**, and the whole background set then passed 6 of 6
  that way. The server and the runner were not at fault. 07's repeats were clean only because the machine was idle.
- **13 rules were each broken on purpose, and all were caught.**
