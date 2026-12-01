# 06: A background script reads the household and notifies while the app is closed

**What to build:** The background tracer bullet. An app's manifest names a background script and an interval. With every page closed, the script runs on time for each person who turned that app's notifications on, reads the household as them and notifies them. A sensor that is over its value when the script runs reaches the phone of the person using the app. The script keeps nothing between runs until 07. See the spec's "The manifest", "Who a run acts for", "The apps runner" and "The timer".

**Blocked by:** 01: The apps runner runs a script in isolation; 05: Notifications are limited and stop when they should

**Status:** done

- [x] `background` takes `script` (a repository `.js` path) and `everyMinutes` (a whole number from 5 to 1,440). Every broken rule is named, on create, overwrite and edit alike. An unknown field inside it refuses the manifest.
- [x] Publishing refuses a script that is missing, empty, a link, not UTF-8 or over its size limit.
- [x] With the fake clock, the real runner and the recording push sender: a person turns notifications on, the interval passes, and the script's read decides whether they alone are notified. Somebody who did not turn them on has no run.
- [x] The served commit's script runs, so a publish or rollback changes the next run. Tree edits and the preview never run on the timer. Turning on notifications also covers scripts published later, with no new approval.
- [x] Each run renews a subscribing session and judges access and reach through 02's module. A shared app's script reads only within its approved reach. A session that ended is passed over for another that lives.
- [x] A suspended household, an `apps` feature that is off or unreadable, an outage or unreadable spaces skips the run and removes nothing, **for the author too**. So does a spaces read refused for the author. A confirmed closed app, or no living session left, ends it.
- [x] The script has the page's reads, with the same arguments, results and envelopes, and `apps.notify` under 05's limits. Session and access are judged again before each send. It has no write call, and a forged write, unknown operation or identity in a message changes nothing.
- [x] No assertion, cookie, session id, push endpoint or address reaches the runner, and the test checks what was sent to it.
- [x] A failed run leaves the next one due on time. Without a runner address or push keys no script runs, and page notifications need only the keys.
- [x] The skill teaches the two fields and that a script is one file with no imports, DOM or writes. The skill tests and snapshot pass with the budget explained. The apps rules state the contracts, above all that a script is never a file. The glossary gains **Background script**.

## Comments

**Done 2026-11-30.** What later tickets build on:

- **`McpServerApps/Background/`**: `BackgroundPoller` (which runs are due, one at a time), `BackgroundRuns` (one run
  for one person: judged, then its calls answered), `ScriptRunner` (the runner's connection, answering a
  `ScriptEnd` with its outcome, error and up to 100 log lines) and `ScriptLibrary` (the `apps` a script is given).
  07's state, 09's fetch and 10's asks are new names in `BackgroundRuns.AnswerAsync` and new members in
  `ScriptLibrary`. Reads and error classes shared with the page are in `Serving/AppLibrary`.
- **The next run is worked out, not stored**, which changes what the spec said. A hash gives each app and person a
  fixed place in the interval, so runs stay spread after a restart, missed ones never bunch up, and 07 has no next
  run to delete. Somebody first seen at a poll is planned from the poll before. Planning from now lost them a whole
  interval when their time had just gone by, and a test that failed now and then showed it.
- **A run reads the script from the served commit each time.** Only the interval is cached, by commit.
- **`ScriptEnd.NeverRan`** is `busy`, `unstarted` or `unreachable`: none of the script ran. Nothing acts on it yet
  (08 decides), so the person's next run is simply at its usual time.
- **Calls**: at most 4 of a run's are answered at once, and the rest wait. There is no limit on how many it makes
  (08). A call that fails on the server is refused `internal_error`, and one still going when the script ends is
  cancelled, so the guide says to `await` every call.
- **The library is one line before the script**, so a script's first line is line 2 of what runs, plus whatever
  Deno's function wrapper adds. 11 measures it for its line numbers.
- **Found while closing, and fixed with failing tests first**: one app's or household's unreadable file stopped
  everybody's runs, and a call that failed on the server was never answered, so its script waited out its 30 seconds.
- **20 rules were each broken on purpose.** 17 were caught at once. Better tests now catch two more: a script
  writing where its app's page may, and scripts running without push keys. The last, a runner that is down
  stopping the poller, changes nothing: the poller catches that failure itself.
- **`RecordingRunner`** (tests) sits in front of the real runner and keeps everything sent to it. The clock is
  shared with the agent through `AppCallsAgent.StartAsync(clock:)`, since it checks how old a sign-in is.
- **An older server refuses a manifest that names `background`**, so after a rollback such an app serves nothing
  until the server moves forward. Its notification devices are kept.
