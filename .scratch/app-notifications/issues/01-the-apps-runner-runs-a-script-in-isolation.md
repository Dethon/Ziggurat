# 01: The apps runner runs a script in isolation

**What to build:** A script sent to the apps runner runs in a Deno process of its own with no permissions, makes calls that whoever sent it answers, and is stopped when it misbehaves, without affecting the scripts that follow. The runner runs one script at a time. Nothing of a built app uses it yet. **This ticket is a gate**: if the memory criterion cannot be met, stop, record what was measured under Comments and ask the user to choose the runtime or isolation again. Tickets 06 to 11 and 13 to 15 wait on that answer; 02 to 05 and 12 do not. See the spec's "The apps runner" and the second seam of its "Testing Decisions".

**Blocked by:** None (can start immediately)

**Status:** done

- [x] The image is pinned by exact version and digest. Its launcher is a small Deno program granted only what listening and starting scripts need. Each script process has no permissions, prompts, remote or npm modules, configuration file or inherited environment.
- [x] **A script is never a file and no run's data is written to disk**: the fixed bootstrap gets it over standard input and evaluates it as the body of an async function. Top-level `await` works in it.
- [x] Against the real image, none of these reads a file that exists: static, JSON, text, literal dynamic and worker imports, each tried in the script and from inside a `data:` module and a `data:` worker. They are also aimed at the launcher's standard input and environment under `/proc`. A test first shows its target file is there.
- [x] Network, file, environment, subprocess, FFI and signal access are each refused, in the script and in a worker.
- [x] One connection is one run. Calls and answers are JSON lines over the script's standard input and output. Unknown, malformed, oversized or too many messages, and too much output, end that run alone.
- [x] An endless loop, a script that never settles and one that leaves a worker open are each killed at the deadline. A disconnection kills the run. No process is left behind, which the test checks.
- [x] **The launcher runs one script at a time.** A second run while one is running is refused as busy and leaves the first alone. The next is taken only once the last script's process has ended, however it ended.
- [x] **The gate**: a script exhausting memory through the JavaScript heap, typed arrays, WASM memory or workers is ended, each kind repeated. The ordinary script straight after each finishes with the right answer, on the same launcher. Each test proves that the memory was really taken and why the process ended. Rounds and limits are recorded under Comments.
- [x] Start-to-exit time and memory through the bootstrap are measured again and recorded.
- [x] Compose runs it with no secret, setting, volume, published port, capability or privilege gain, a read-only filesystem, and memory and process limits. Its internal network is shared with the apps server alone and is not the checks' browser's. The deployment conformance tests hold all of this and the pin.
- [x] The runner's tests share a container where they can. Their effect on the suite's time is measured and recorded.
- [x] The apps rules state the runner's contract, and the glossary gains **Apps runner**.

## Comments

**The first memory gate failed (2026-11-30), with four scripts at once. See the decision at the end.**

What was tested: one container with 768 MB, no swap and a limit of 4,096 processes and threads. Four scripts ran at
once, three exhausting memory and one ordinary. The ordinary one held 20 MB and could finish only after the
other three had ended. Each script's `oom_score_adj` was 500 and the launcher's was the default. The kernel's
`oom_kill` count was read from the container's cgroup. Deadlines were not enforced yet, so the launcher killed
nothing itself.

- **The gate test** (5 rounds a kind): the JavaScript heap, typed arrays, WASM memory and the worker flood passed.
  **Workers holding memory failed in round 4**: the kernel made 4 kills for 3 hogs, and the fourth was the
  ordinary script. Rounds 1 to 3 made 3 kills each.
- **A separate probe** of the same image and scripts (25 rounds a kind, 3 for the heap, 103 in all): the ordinary
  script was lost **once, again with workers**. The launcher was never lost and the container never restarted.
- **Why is not proven.** A likely cause is the kernel picking another script while it is still freeing the memory of
  a killed one with many threads. Whatever the cause, scripts sharing one limit depend on which process the
  kernel picks. Other limits could make this rarer, but would not rule it out.
- **The same probe with a container for each slot** (4 containers, 192 MB each, one script in each): the ordinary
  script was lost in **none of 103** rounds, and no launcher was lost or restarted. Here this does not rest on
  counting rounds. Each container has its own limit, so running out of memory in one cannot make the kernel pick
  a process in another. An ordinary script's container peaked at 49 MB, and each container used 15 to 26 MB at
  rest (54 MB for the shared one after its rounds).
- An earlier bug found by the gate: a script that died before saying how it ended crashed the first launcher,
  ending every script. The launcher now handles that.

**The user's decision (2026-11-30): a poller runs scripts one at a time.** The runner stays one Deno container and
the launcher refuses a second run while one is running. With no other script there, none can be ended in another's
place. The four-container layout measured above is not needed, and stays the way to add capacity later. The spec,
this ticket, 08 and 13 were changed to match, and the gate now tests a script and the one after it.

**The gate passed with one script at a time (2026-11-30): 6,060 rounds, no failures.** Each round ran a script that
exhausts memory, then an ordinary one straight after it, on the same container. It had 256 MB, no swap, a limit of
4,096 processes and threads, and started exempt (`oom_score_adj: -1000`).

| What exhausts memory | Rounds | Ended for memory | Next script failed | Container restarts |
|---|---|---|---|---|
| Workers that each hold 4 MB | 1,000 | 1,000 | 0 | 0 |
| Workers started without end | 1,000 | 1,000 | 0 | 0 |
| WASM memory | 1,000 | 1,000 | 0 | 0 |
| The JavaScript heap | 60 | 60 | 0 | 0 |
| Typed arrays | 3,000 | 3,000 | 0 | 0 |

The committed launcher, bootstrap and Dockerfile are exactly the ones tested (by hash). The suite repeats 10 rounds
a kind (3 for the heap). There it also checks how much each script held, the kernel's own count of what it ended,
and that the same launcher process ran every script. **Those few rounds will miss failures this rare**, so run
thousands again after a change to the launcher, the bootstrap, Deno or the container's limits. They were run again for
the launcher of 16 and of 17, with no failures.

**None of those rounds was the deployment's case, and 18 found what they missed.** Another container had always read
Deno first, and held its 96 MB of cached file. Where the runner reads it first, it holds them, and two things went wrong:
a script out of memory was never ended, and some runs never started. **So the rounds are now run on a Deno
nothing has read** (a copy of the file in a new image layer, with its cached pages dropped before each kind), with the
container's disk reads capped and a watchdog on the machine's disk: without the fix they read it at 157 MB/s. 18 has the results.

**It failed twice on the way, after the move to one script at a time.** Each part of the fix was needed:

1. **The kernel ended the launcher** right after the script. The kernel's log showed both in the same second. A lower
   score than the script's did not prevent it, so the launcher is now exempt. Without the exemption, 300 typed-array
   rounds restarted the container 4 times, with or without the wait below.
2. **The next script found the container still full.** The ended process was gone before its memory was. A script now
   starts only once usage is under 128 MB (since 18, cached files aside). Without that wait, 2 of 300 rounds failed, both with about 255 MB in use.
   With it, a probe had none in 300, but the real launcher still failed.
3. **Even the shell that waits could not always start** (`can't fork: Out of memory`), in 9 of 1,200 rounds. A script
   is now sent only to a process that has said it is ready. One that fails before that has run none of the script
   and is started again, for up to 5 seconds, then the run ends as `unstarted`. An earlier build with this had 0
   failures in 3,000.

**What later tickets build on:**

- A connection sends `{ type: "run", script, deadlineMs }`, then is sent `call` (`id`, `name`, `args`) and `log` messages.
  It answers each call with `{ type: "answer", id, value }` or an `error`, whose fields are thrown to the script. The
  last message is `{ type: "end", outcome, error? }`. The outcomes are in `.claude/rules/apps.md`, "The apps runner".
  `busy` and `unstarted` mean that none of the script ran. The script is given `call` alone: 06 builds `apps` on it.
- A script may say 1,000 lines, 1 MB in one and 8 MB in all, and be answered 16 MB. 10 decides how an ask's images fit.
- `bootstrap.mjs` is **the one file a script can read**, as text, since Deno has already loaded it. It is fixed and
  public. Nothing secret, and nothing of anybody's, may go in it. Every other file was refused in every form of
  import that Deno supports, from modules and from workers, the launcher's own files in `/proc` among them.
  `with { type: "bytes" }` is not supported by this Deno. **A module that imports the bootstrap waits for itself**,
  so its run ends at the deadline.
- The launcher cannot read the cgroup's files without every permission, so the shell reads them.
- **Cost, through the bootstrap:** from connecting to the end of an empty script took 19 ms (median of 50; p95 23,
  longest 40). A near-empty script held 34 to 35 MB (5 runs). The container peaked at 78 MB in those runs.
- **Suite time:** 51 tests in one chain of about a minute. They do not make the suite longer: it took 147 s with them
  and 147 s without. It ends on the Camoufox tests, not on these. The roughly 90 s in the spec is older than this
  branch's base.
