# 01: The apps runner runs a script in isolation

**What to build:** A script sent to the apps runner runs in a Deno process of its own with no permissions, makes calls that whoever sent it answers, and is stopped when it misbehaves, without affecting the scripts that follow. The runner runs one script at a time. Nothing of a built app uses it yet. **This ticket is a gate**: if the memory criterion cannot be met, stop, record what was measured under Comments and ask the user to choose the runtime or isolation again. Tickets 06 to 11 and 13 to 15 wait on that answer; 02 to 05 and 12 do not. See the spec's "The apps runner" and the second seam of its "Testing Decisions".

**Blocked by:** None (can start immediately)

**Status:** ready-for-agent

- [ ] The image is pinned by exact version and digest. Its launcher is a small Deno program granted only what listening and starting scripts need. Each script process has no permissions, prompts, remote or npm modules, configuration file or inherited environment.
- [ ] **A script is never a file and no run's data is written to disk**: the fixed bootstrap gets it over standard input and evaluates it as the body of an async function. Top-level `await` works in it.
- [ ] Against the real image, none of these reads a file that exists: static, JSON, text, literal dynamic and worker imports, each tried in the script and from inside a `data:` module and a `data:` worker. They are also aimed at the launcher's standard input and environment under `/proc`. A test first shows its target file is there.
- [ ] Network, file, environment, subprocess, FFI and signal access are each refused, in the script and in a worker.
- [ ] One connection is one run. Calls and answers are JSON lines over the script's standard input and output. Unknown, malformed, oversized or too many messages, and too much output, end that run alone.
- [ ] An endless loop, a script that never settles and one that leaves a worker open are each killed at the deadline. A disconnection kills the run. No process is left behind, which the test checks.
- [ ] **The launcher runs one script at a time.** A second run while one is running is refused as busy and leaves the first alone. The next is taken only once the last script's process has ended, however it ended.
- [ ] **The gate**: a script exhausting memory through the JavaScript heap, typed arrays, WASM memory or workers is ended, each kind repeated. The ordinary script straight after each finishes with the right answer, on the same launcher. Each test proves that the memory was really taken and why the process ended. Rounds and limits are recorded under Comments.
- [ ] Start-to-exit time and memory through the bootstrap are measured again and recorded.
- [ ] Compose runs it with no secret, setting, volume, published port, capability or privilege gain, a read-only filesystem, and memory and process limits. Its internal network is shared with the apps server alone and is not the checks' browser's. The deployment conformance tests hold all of this and the pin.
- [ ] The runner's tests share a container where they can. Their effect on the suite's time is measured and recorded.
- [ ] The apps rules state the runner's contract, and the glossary gains **Apps runner**.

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
