# 01: The apps runner runs a script in isolation

**What to build:** A script sent to the apps runner runs in a Deno process of its own with no permissions, makes calls that whoever sent it answers, and is stopped when it misbehaves, without disturbing any other script. Nothing of a built app uses it yet. **This ticket is a gate**: if the memory criterion cannot be met, stop, record what was measured under Comments and ask the user to choose the runtime or isolation again. Tickets 06 to 11 and 13 to 15 wait on that answer; 02 to 05 and 12 do not. See the spec's "The apps runner" and the second seam of its "Testing Decisions".

**Blocked by:** None (can start immediately)

**Status:** ready-for-agent

- [ ] The image is pinned by exact version and digest. Its launcher is a small Deno program granted only what listening and starting scripts need. Each script process has no permissions, prompts, remote or npm modules, configuration file or inherited environment.
- [ ] **A script is never a file and no run's data is written to disk**: the fixed bootstrap gets it over standard input and evaluates it as the body of an async function. Top-level `await` works in it.
- [ ] Against the real image, none of these reads a file that exists: static, JSON, text, literal dynamic and worker imports, each tried in the script and from inside a `data:` module and a `data:` worker. They are also aimed at a running sibling's and the launcher's standard input and environment under `/proc`. A test first shows its target file is there.
- [ ] Network, file, environment, subprocess, FFI and signal access are each refused, in the script and in a worker.
- [ ] One connection is one run. Calls and answers are JSON lines over the script's standard input and output. Unknown, malformed, oversized or too many messages, and too much output, end that run alone.
- [ ] An endless loop, a script that never settles and one that leaves a worker open are each killed at the deadline. A disconnection kills the run. No process is left behind, which the test checks.
- [ ] **The gate**: at the configured concurrency, ordinary scripts run beside ones exhausting memory through the JavaScript heap, typed arrays, WASM memory and workers, each kind repeated. Every ordinary script finishes with the right answer, and the launcher then runs another. Each test proves that the memory was really taken and why the process ended. Rounds, concurrency and limits are recorded under Comments.
- [ ] Start-to-exit time and memory through the bootstrap are measured again and recorded.
- [ ] Compose runs it with no secret, setting, volume, published port, capability or privilege gain, a read-only filesystem, and memory and process limits. Its internal network is shared with the apps server alone and is not the checks' browser's. The deployment conformance tests hold all of this and the pin.
- [ ] The runner's tests share a container where they can. Their effect on the suite's time is measured and recorded.
- [ ] The apps rules state the runner's contract, and the glossary gains **Apps runner**.
