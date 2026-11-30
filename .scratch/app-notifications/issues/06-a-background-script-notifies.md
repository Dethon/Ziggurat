# 06: A background script reads the household and notifies while the app is closed

**What to build:** The background tracer bullet. An app's manifest names a background script and an interval. With every page closed, the script runs on time for each person who turned that app's notifications on, reads the household as them and notifies them. A sensor that is over its value when the script runs reaches the phone of the person using the app. The script keeps nothing between runs until 07. See the spec's "The manifest", "Who a run acts for", "The apps runner" and "The timer".

**Blocked by:** 01: The apps runner runs a script in isolation; 05: Notifications are limited and stop when they should

**Status:** ready-for-agent

- [ ] `background` takes `script` (a repository `.js` path) and `everyMinutes` (a whole number from 5 to 1,440). Every broken rule is named, on create, overwrite and edit alike. An unknown field inside it refuses the manifest.
- [ ] Publishing refuses a script that is missing, empty, a link, not UTF-8 or over its size limit.
- [ ] With the fake clock, the real runner and the recording push sender: a person turns notifications on, the interval passes, and the script's read decides whether they alone are notified. Somebody who did not turn them on has no run.
- [ ] The served commit's script runs, so a publish or rollback changes the next run. Tree edits and the preview never run on the timer. Turning on notifications also covers scripts published later, with no new approval.
- [ ] Each run renews a subscribing session and judges access and reach through 02's module. A shared app's script reads only within its approved reach. A session that ended is passed over for another that lives.
- [ ] A suspended household, an `apps` feature that is off or unreadable, an outage or unreadable spaces skips the run and removes nothing, **for the author too**. So does a spaces read refused for the author. A confirmed closed app, or no living session left, ends it.
- [ ] The script has the page's reads, with the same arguments, results and envelopes, and `apps.notify` under 05's limits. Session and access are judged again before each send. It has no write call, and a forged write, unknown operation or identity in a message changes nothing.
- [ ] No assertion, cookie, session id, push endpoint or address reaches the runner, and the test checks what was sent to it.
- [ ] A failed run leaves the next one due on time. Without a runner address or push keys no script runs, and page notifications need only the keys.
- [ ] The skill teaches the two fields and that a script is one file with no imports, DOM or writes. The skill tests and snapshot pass with the budget explained. The apps rules state the contracts, above all that a script is never a file. The glossary gains **Background script**.
