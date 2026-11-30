# 13: A check runs the background script twice

**What to build:** A check runs the app's background script before anyone relies on it, in the runtime that will run it. The second run starts from what the first saved, so a script that notifies on its first look, or again with no change, shows up at once. See the spec's "Checks".

**Blocked by:** 07: A background script remembers what it saw; 09: A background script follows a public page; 10: A background script asks the assistant, which changes nothing through files or actions; 12: A check shows what a page would have sent

**Status:** done

- [x] A check of an app with a background script runs the working tree's script twice in the real runner, once a check and not once a viewport. The first run starts from empty state and the second from what the first saved. Nothing is left afterwards, and real state is never read or changed.
- [x] Both act as the check's person on its own call token, never renewed and never an assertion, under the tree's manifest. They work before the app is published and with nobody subscribed.
- [x] Reads and fetches are real and under the same rules. Notifications are judged and mocked, nobody is notified and no real limit is used.
- [x] Asks are real and counted, so both runs may make the same one. **Their file writes and `exec` are refused as on the timer, not mocked**, although a check's page asks are mocked. The agent must tell the two apart on what it verified.
- [x] The report gives each run's ending, console, error, refused calls and mocked notifications. The summary lists failures and mocked notifications for each.
- [x] A run that fails or is stopped makes the check exit 1. A refused call the script handles does not. If the first run does not end normally, the second starts from empty state, and the report says so.
- [x] The runs go ahead of the timer's waiting runs but never stop one under way. Waiting counts against the check's deadline, and the report says how long they waited and when a run was cut short or never started. Without a runner, the check says that the script could not be run and does not pass.
- [x] A check's failed run is in its report and not in the app's errors.
- [x] The skill teaches the two runs and that their asks may be made twice. The skill tests and snapshot pass, and the apps rules are updated.

## Comments

**Done 2026-11-30.**

- **`BackgroundCalls` answers every script call**, for the timer's runs and a check's. They differ only in what a
  `ScriptCaller` brings: the proof, the files, the state and what becomes of a notification. A check can't be looser
  or stricter than a real run in how it judges a call.
- **`RunnerTurns` decides who runs next.** A check's two runs hold **one** turn, because the timer could otherwise
  run something between them. A held turn is never taken, and one given up just as it arrives is passed on
  (tested with 2,000 races).
- **The runs go on beside the viewports**, since either may take most of the check. The check waits for both.
- **A run's console and refusals are recorded as they happen** (`ScriptRecord`), so one cut short at the check's
  deadline still shows what it had said. A real run's console is still kept nowhere.
- **Notifications** are judged for shape, and by the daily limit against a count of the check's own across both
  runs. Without push keys they are refused as a page's are, and the script still runs.
- **`busy` is tried again** each second until the check ends. `unreachable` and `unstarted` are not, and fail the check.
- **`--only` still runs the script twice**, with its asks. Ticket and spec name no way to leave it out.
- **A check's asks** carry its call token and `Background`. `AppTurnAgentTests` shows the agent refusing their
  writes and not mocking them.
- The file system conformance test now takes the apps mount from the server's own registration.

**A flaky test of mine was found because it failed for a break that could not affect it.** It moves the clock on 12 s
while a check waits, which about 8% of the time reaches another due time of one of its apps, so one more run
followed. I first suspected the runner answering `busy` after the test before, and that was wrong: no run in any
of those rounds ended that way. Putting the same break back, and keeping the output, showed the real order. The
test now looks at the first few runs only, and it and the new order test passed 40 of 40.

**14 rules were each broken on purpose, and all are caught.** At first two were not, and one had not compiled, so it
had tested nothing. One test checked before a second handover could happen, and nothing had a timer run in line
before the check asked.
