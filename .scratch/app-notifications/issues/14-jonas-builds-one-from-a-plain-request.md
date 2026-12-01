# 14: Jonas can build a notifying app from a plain request

**What to build:** Somebody asks for an app that tells them when something changes, and the agent has what it needs to build, check and publish one. The earlier tickets taught each new name as they added it. This one makes that teaching whole, and drives everything on a local stack. See the spec's "Deployment, teaching and vocabulary".

**Blocked by:** 05: Notifications are limited and stop when they should; 08: Many background scripts take turns fairly; 11: A failed background script reaches the app's errors; 13: A check runs the background script twice

**Status:** done

- [x] Read from start to finish, the skill covers choosing a source, what to compare, the interval, a quiet first look, when an ask is worth it (17 took asks away from scripts), the limits, checking and how to read a failure. Its example script runs unchanged in the real runner, held by a test.
- [x] The skill's description covers being told or notified by an app, without taking plain watch, schedule or reminder requests from their own skills. Both budgets are set to what is measured, with the reasons beside them.
- [x] Every name, code and number the skill teaches is held to the code or the shipped settings.
- [x] The glossary's **Built app** no longer says that one changes nothing, and **Background script** and **Apps runner** match what was built. The rules describe the shipped behaviour with no interim wording, the spec records what changed on the way, and no ADR is written.
- [x] `dotnet test` passes whole, and its time is recorded against the roughly 90 seconds before.
- [x] On a local stack with the real containers, a home with a test sensor and a stand-in public site: one person builds and shares an app, and **another** turns on its notifications. A sensor change and a page change each notify that second person alone with the app closed. The site's address must pass the public-address rule, which is not relaxed to make this work. If no such site can be used, the fetch half is driven in 15, and Comments say so.
- [x] The same pass covers signing out, unsharing, turning the `apps` feature off and on, a rollback, and a restart. Defects found are fixed with a failing test first. Results go under Comments.
- [x] No test or pass makes a paid model call without the user asking. An eval scenario for this is offered, not run.
- [x] Comments list the deployment steps in order, with the images to build (the base image first) and what a rollback does: an older apps server refuses a manifest naming `background`, so an app published with one does not open until the server moves forward.

## Comments

**Built on 2026-11-30**: the guide in `d362463ac`, its update for the new design in `9112c6d56` (ticket 16).

### The skill

- **These figures are from before ticket 17**, which has its own.
- It goes from choosing a source to reading a failure, and its example runs as it is written in the real runner
  (`TheSkillsExample_RunsAsItIsWritten`). The body is 4,640 tokens of its 4,640, and the description 130 of 130.
- The skill tests hold the names, codes and numbers it teaches to the code and the shipped settings.

### The stack passes

**Both came before ticket 17, so the 5-second limit, slowing, sharing time and the Background page were not seen on the stack.**

Both ran on 2026-11-30 and into the next day, on the smoke stack (127.0.0.1) with its data kept, as the user chose. The
agent had no real key. A scripted stand-in model made its tool calls, so **the pass made no paid model call, and it does
not show what a real model would write**. The kit, the household's own servers, Home Assistant, the runner, Chromium's
check, the proxy and the agent's tools were the real ones. The public site and the push service were one
stand-in at a public address, on a network with no way out (155.55.55.0/24), with a certificate from an authority of its own.
**The public-address rule was not changed**: the apps server only trusted that authority.

**First pass (the design before 16): 12 of 12 checks, 8 pushes, one for each change expected.** A published script ran on
the timer with the app closed, through a sensor change, a page change, an unpublished edit, a publish, a rollback
and a restart. Nothing came with the feature off, the app unshared, the app shared again, or the member signed out
(5 min 45 s each). What it shows of turning on, delivery and sign-out is of the old design only.

**Second pass (16's design, images from `b240118ba`, every one rebuilt, base image first, and those checked had the new
code): 21 of 21 checks, 5 pushes, all to the member.** The author had WebChat's notifications on throughout, never turned
the app on, and got **none**. Each person's device was added by WebChat's own page through its hub and into its store;
only the push service behind the browser was stood in for.

| Step | Result |
|---|---|
| The app turned on with WebChat's on nowhere | `webchat`, nothing kept, and its link opened WebChat |
| WebChat's turned on for both people | one device each in WebChat's store |
| The app's page hands over its author's device | 400, nothing kept |
| The member taps the button | on, no prompt; a quiet first look |
| A sensor change and a page change | both, in one run, 297 s after the change |
| The server restarted; the feature off, then on | told after each; nothing while off, and the choice kept |
| The member signs out | nothing sent; WebChat's store lost their device, not the author's; the choice and state were kept |
| They sign in and open WebChat, with no tap in the app | WebChat added the device again, and a run told them what had changed meanwhile |
| Turned off in the app; then on again and unshared | each ended the choice and the state, and left WebChat's device alone; nothing was sent after either |

- At every app step but following the link to WebChat, the app's page asked nothing of the browser's permission prompt
  or push API.
- A check of the app ran its script twice in the real runner. During both passes the stand-in site was asked for
  `/price` alone.
- **Nothing private was found in the logs** of `mcp-apps` (1,898 lines), the agent or the chat hub: no title, push
  address or device name. One line matched the first search, on a duration of `30020.5765ms`.
- **Not driven here**: a fetch redirected to a private address (in tests only), a real push service and a real tap (15).
- **How the stack was left.** Settings were put back and compared. The six earlier apps were the same as in the backup,
  errors and check output aside; the kitchen watch, schedule and vault files were still there; and the sensor was at 19.2. Added and
  left: the app `p24-watch` and the people P24 Author and P24 Viewer. The two test people's
  WebChat devices, which named the stand-in push service, were removed. **At the user's choice, its deployment was
  then rebuilt at `cf4c82d4c` (2026-12-01), with its own keys back and the stand-in model removed**, so its chats cost
  money again; no chat was started. The running code has the label and the last fixes, the runner's files and limits
  are the expected ones, and its kit reconnected. The kit was not rebuilt, so it has no browsing fix. The `:latest`
  tags are shared by every checkout, so any later `up` recreates it on whatever was built last: build the images first,
  base image first. Both passes' logs are in `~/.cache/ziggurat-manual-driver/p24-backup-20261130-2136`.

### Found on the way

- **The code review** (two reviewers, one for standards and one for the spec) found the hole that 16 closes, the two
  failures fixed in `b09999372`, and rules, comments and tests that were wrong or unsafe. Left as they are: some small
  duplications, such as a one-line clip used twice.
- **`HungPageBrowseTests` failed beside another session's 32-core load**, and 5 of 17 times when that was repeated. It
  was a fault in browsing, from before this branch. A page that hangs before the browser says it committed was called
  a timeout, and its tab was left running. Fixed in `170b79834`, with a test that needs no load.
  Afterwards, that test, the new one and one for a site that never answers passed 12 of 12 rounds beside 32 busy
  cores. Had nothing changed, 12 passes in a row of the first would be about a 1.6% chance.
- **An E2E image can be another checkout's.** `TestHelpers.EnsureImageAsync` compares source times with a stamp that
  every checkout shares, never what is in the image (found by the session on `resumable-tunnel`). Not changed here. Build
  the images an E2E run uses first, base image first, when more than one checkout is in use.
- **WebChat's own removal of a device goes by its address alone**, as it did before this branch, so a device can be
  lost if its person signs in again just as its old session is judged. `RemoveUnchangedAsync` would close that too.
- **`resumable-tunnel` adds a flag for the operations that change something.** This branch had one too, until
  ticket 17 removed it, so there is nothing to combine.

- **A second review, of everything after the first** (`b489d53a2` to `924ac84b8`), found nothing that reaches another
  person's device or an address outside the app's own. It did find that an app's name could pass for WebChat's, and
  that a run was done though a call it had not waited for was never answered. It also found two smaller faults, and that
  these steps had left out the kit. Fixed in `0fb48f91e` (16 has the details), each with a failing test first.
  **Both stack passes came before those fixes**, so what is shown now starts with "App · ", and that was not seen there.

### The suite's time

Before ticket 17, which has its own figure:

**12,834 passed, 0 failed, 225 skipped, in 2:35** on `5a53d417f`, the final code (2:33 for 12,814 tests before the second
review's fixes; 2:38 for 12,777 on `b489d53a2`), against the roughly 90 seconds before. All were on a machine with no
other work. The skipped ones include the smoke tests and the evals, which run only when asked. WebChat's worker showing an
app's "App · " title was among those that ran, in real Chromium.

- **What sets it is two Camoufox browser chains**, which ended at 147 s and 142 s in the 2:33 run, as do the times below. Each holds a test of a hung page that
  waits out two real limits, 30 s for the load and 60 s for the page to answer. `HungPageBrowseTests`, in the
  longer chain, was there before this branch. The other, `HungBeforeCommitBrowseTests`, is new here, and was put in
  the chain where it does not make the run longer.
- **The apps runner's four chains end at 99 s at the latest**, so they do not set it. The other chains with the latest ends finish at
  99 to 107 s, among them the checks of built apps, Lemonade and WebChat's end-to-end tests.
- A first run took 3:35. It rebuilt the end-to-end images, which had been built by hand, since that leaves the stamp
  the tests go by as it was. Those tests started at 148 s instead of 9 s.

### The eval scenario (written and run in 18)

"Make me an app that tells whoever uses it when the bedroom is too warm." The agent should load the skill, read the
sensor, stay quiet on the first look, compare with what it saved, offer a button, act on
`webchat`, run `./check` and read both runs, then publish. It was only described here: an eval stack had no built
apps. 18 gave it them, with a living room in place of the bedroom, and ran it when the user asked.

### Deploying it, in order

Needs the user's word first. There is no migration, no new secret, and no change to the proxy. The tenant kit's
settings don't change, but **its web search server has the browsing fix** (`170b79834`), so each kit is rebuilt too.

1. Back up the volumes and tag the running images, as for any deploy.
2. Check that the deployment has its push keys (`WEBPUSH__*`), which WebChat uses already, and that the host can hold
   a container to 352 MB with no swap and lock 128 MB of it in memory (compose's `memlock`).
3. Build **`base-sdk` first**, then `observability`, `accounts`, `webui`, `mcp-channel-signalr` (18's fix to dropping a
   phone), `apps-runner` and `mcp-apps`. In each kit, build **its `base-sdk` first**,
   then `mcp-websearch`, the one server that browses. Nothing else's behaviour changed, the agent's included (ticket 17); building
   everything, as `update.sh` does for both the deployment and the home's kit, is fine. Other households' kits are their
   own to update, and until then their browses still call a page that hangs this way a timeout.
4. Bring them up. This makes the new `apps-runner` container and its internal network. Where each is started by hand: `observability`
   (an older one logs an error for each run it is told of), `accounts` (an older one refuses the new view, so nothing is
   sent or run, and nothing is turned off), `webui` (its new worker), `apps-runner`, then `mcp-apps`. `mcp-channel-signalr`
   can be brought up at any time. Each kit's
   `mcp-websearch` can be brought up at any time. The order is not a must: no published app has a script yet.
   A dashboard already installed or open may keep its older client, without the Background page, until it is reloaded.
5. Check the runner's limits with `docker inspect` (memory and swap 352 MB, `memlock` 128 MiB, `oom_score_adj` -1000, 4,096 pids, a
   read-only filesystem, no capabilities), and that only it and `mcp-apps` are on its network. Compare the proxy's
   running configuration with the file.
6. Run the gate on a copy of the runner, away from the live one, then the phone pass (15).

A phone whose WebChat still has the older worker shows an app's notification, and a tap opens the app in WebChat's window
until the worker is replaced.

### What a rollback does

- **The agent can be put back at any time**: this branch changes nothing in it. (An earlier version warned against that,
  because of a script's asks. Ticket 17 removed them.)
- **An older `observability`** logs an error for each run while `mcp-apps` is new, and has no Background page. Other
  figures go on as before.
- **An older `mcp-apps` refuses a manifest that names `background`**, so an app published with one does not open until the
  server moves forward again. Other apps open. No script runs and no app notifies. Any other app's page that calls
  `apps.notifications` finds no such thing in the older library, so it needs a version without it.
- **It leaves `choices`, `notified` and `state` as they are**, and they are used again when it moves forward. Until then, it counts
  them towards the app's 50 MB (at most 64 KB of state for each person), and deleting an app still deletes them.
- **An older `accounts`** refuses the `apps` feature view: nothing is sent or run, and nothing is turned off.
- **An older `webui`** serves the older worker, which still shows an app's notifications (see above).
