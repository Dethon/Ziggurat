# 18: What a real build and a cold runner showed

**What to build:** the three things the user asked for after 17. A real model builds an app that notifies, as ticket 14 describes. A WebChat device is not lost when its person signs in again at the wrong moment. End-to-end tests cannot run another branch's code. Plus whatever they turn up in this feature.

**Blocked by:** 17: The timer stays fair and fast, and scripts decide without the assistant

**Status:** done

- [x] A scenario has a real model build the app from a plain request, and holds it to what it does: its own script runs as the timer runs it, quiet on a cool room, telling once as it turns hot, and quiet while it stays so
- [x] No other scenario's agent, tools or prompt changes. The harness is proved with no model
- [x] A device that is signed in on again as it is dropped is kept, and so is one being saved, replaced or turned off at that moment
- [x] Every checkout's tests build and run their own images on their own base. They are known by what their source says. A full run leaves every other image and container as it was
- [x] A script out of memory is ended where the runner was the first to read Deno, as the deployed one is, and the script after it runs. Ticket 01's thousands of rounds pass there
- [x] The full suite passes with the latest `master` merged in, and the rules, deploy steps and PR say the same

## Comments

**Built on 2026-12-01.** A read-only review then found 12 things, **all fixed** (`4c6dbeaca`, `c5ddca75f`, `f4f5bf5aa`, `8f1dd7e0d`).
The worst: an edit made while a base image built left what was built on it stale for good, and the eval could
count a button named only in an app's own checks.

### The runner, where it is the first to read Deno

**Two bugs, both in this branch, and both missed by all four earlier sets of 6,060 rounds.** A container is charged for the files it is first to
read. In every earlier test another container had read Deno's 96 MB already, and held them. In the deployment nothing else
reads that file, so the runner would.

- **A script out of memory was never ended** (`2cb14b4b2`). The kernel could always drop some of Deno, which was then
  read off the disk again. In the first 12 rounds the container reached its limit over 900,000 times, nothing was ended, and this
  machine's disk was read at 157 MB/s. Starting any container took 20 to 45 seconds, and over two minutes once. **One script could have
  slowed everything on the server.** The launcher now locks Deno's files in memory before it takes a script, so there is nothing to drop.
  With the same first read, such a script is ended in about 0.15 s and the next takes 0.02 s.
- **Scripts could fail to start** (`7736ed8f4`). A process waits for the container to hold under 128 MB, and cached files
  were counted, so it held 92 MB at rest. A few scripts that left answers unread took the launcher past the rest, and
  runs, whoever's they were, ended `unstarted`. I looked because five of the runner's tests ended after 5 seconds beside another
  session's load. Whether this is what ended those five is not known.

**What changed:** the container's limit is 352 MB (the 256 it had, and 96 for those files), with `memlock` at 128 MiB. The
launcher also needs `--allow-ffi` for one library and `--allow-read` for that library's directory. Scripts still get no
permissions, and the filesystem is still read-only. One that cannot lock the files does not start, so no script runs.

**6,060 rounds on the final launcher, Deno and the limits, starting each kind on a Deno nothing had read** (11:38:30 to 12:25:19): no
failure, no restart, and almost no waiting for the disk. All three files match the commit. Deno's 96 MB was out of the cache
before each of the five kinds; libc's 1 MB was in it before one.

| What the script used up | Rounds | Ended for memory | Next script failed | Container restarts |
|---|---|---|---|---|
| Memory in workers | 1,000 | 1,000 | 0 | 0 |
| Workers started without end | 1,000 | 1,000 | 0 | 0 |
| WASM memory | 1,000 | 1,000 | 0 | 0 |
| The JavaScript heap | 60 | 60 | 0 | 0 |
| Typed arrays | 3,000 | 3,000 | 0 | 0 |

**Run these rounds with the container's disk reads capped and a watchdog on the disk.** My first try, uncapped, slowed this
machine for about ten minutes (11:22 to 11:32) and spoiled a test run of another session's. My first attempt to stop it failed, and I had said it was stopped.

### The eval (`AppScenarios`)

An eval stack had no built apps, so the scenario and what it runs on were written now. On Jonas's shipped model
(`deepseek-v4.1-flash-1017`), five passes of three runs each cost **$0.25 in all**. Each run published one app. Checked again with the final
rules, all 15 pages have code to turn notifications on, 14 lead to WebChat, and none of the apps asks the assistant.

| Pass | What it ran on | Apps that told as they should | Runs the scenario passed |
|---|---|---|---|
| 1 | as first written | 3 of 3 | 1 of 3: the other two read a watch and opened the app, which the scenario did not allow |
| 2 | looking at anything allowed | 2 of 3 | 1 of 3: another page had no link to WebChat |
| 3 | after the fix to `path` | 2 of 3 | 2 of 3 |
| 4 | after the skill's line on old readings | 3 of 3 | 3 of 3 |
| 5 | the final skill, stricter checks, latest `master` | 3 of 3 | 2 of 3: the other read the sensor's past, which is allowed now |

**Passes 1 and 2 failed the scenario, which needs 2 of 3.** Its list of allowed calls was widened to what only
reads and to the sandbox's own commands. What an app has to do was never loosened. Since the fixes, 6 of 6 apps have worked. That is too few to say how often a build goes wrong.

What real builds showed:

- **An app could be published that failed whenever it had something to tell** (`0cbffa8b9`). A script used
  `path: './'`, which was refused, so it threw each time the room was hot. Its check was clean, because the room was cool and neither run reached that line.
  A path is now taken from the app's root however it is written, and judged after that, so another site
  is refused as before. The skill says that a check may never reach what tells, and how to have it judged.
  **A check still cannot reach it by itself.**
- **An app took a steady sensor for a dead one** (`1f03bbeee`). Home Assistant moves `last_updated` only when something changes, and nothing else in
  `state.json` tells them apart. The skill now says so. The harness's readings had kept an old date; they now change five minutes before each run.
- **Left as they are:** one page in 15 had no link to WebChat, and in the first pass two apps called turning notifications on per device
  (it is for all of a person's devices). The skill already says both.

### WebChat's devices (`6dfb7fa4c`, `4c6dbeaca`)

- Dropping a device whose session had ended, or that answered 410, removed whatever was kept of it by then. It is now
  removed only as it was read.
- The same gap was in turning a device off, and in cleaning up a space's stale entries.
- **The review found it in saving too, and that is the everyday case**: WebChat replaces its device's address each time it opens. A space read
  meanwhile took the new address for a stale entry, so that device got nothing from that space until somebody opened it there again. A save is
  now one transaction.
- Nine deliberate breaks of the first change and five of the second are each caught by a test. One got past them at first.
- **Not closed:** if a push to the old address is answered 410 just before it is replaced, the old device is dropped with its spaces, and the new
  one is only in the space that is open.

### The tests' images (`58c8ebfec`, `c5ddca75f`)

Each checkout's are `ziggurat-tests-<checkout>/<name>:latest`, built on its own `base-sdk` and labelled with a hash of their source and their base's.
Each new test failed on the old way first, the review's race included. A checkout's first run builds its own images, so it is slower. **`camoufox`, `lemonade`
and `tse-extractor` still reuse compose's image**, whichever branch built it. No end-to-end test uses those.

### The full suite

**13,224 passed, 0 failed, 226 skipped, in 2:40** on `db2d4fa66`, with the latest `master` (`8800f00fc`) merged in. It rebuilt no images.
The run before it, on the merge before `master`'s last test fix, took 4:27 because it built all of this checkout's images, with the same counts.
**Across both, all 123 other image tags and all 37 containers stayed the same**, so tests no longer move the images a running stack uses.
Only the scenario's list of allowed calls and docs have changed since.

None of this has run on the smoke stack or the deployment.
