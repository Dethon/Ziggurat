# Built apps that notify their viewer

Status: ready-for-agent

## Problem Statement

A built app works only while somebody is looking at it. An app showing the freezer's temperature cannot
say that it is warming, and one following a public page cannot say that the page changed. The person has
to remember to open the app, which is what they wanted the app to save them from.

The apps server serves static files, so nothing of an app runs once its page is closed. An app can create
a watch or a schedule, but each fire is a turn of the agent, paid from the household's credit, and its
answer arrives in a new chat rather than from the app. Nothing shows a notification as the app's own or
opens the app when it is tapped.

## Solution

A built app may notify **the person using it**, whoever built it, through WebChat's own notifications: on the
devices where that person has them, opening the app when tapped. Consent is that person's, given with a
button in the app. No owner approves it, and the approved reach gains no field. **An app never says where
anything is sent** (ticket 16).

What is worth a notification differs from app to app (a Home Assistant sensor, a public page), so the app
decides. Its open page can notify at once. Its **background script**, shipped in its repository, can notify
while the app is closed. The apps server runs the script on a timer, as each viewer who turned
notifications on. The script reads what the app may read, fetches the origins the app was granted,
compares them with what it saved last time, and notifies when that is worth doing. **What it tells is always
decided by its code and never by a model**: a script cannot ask the assistant (the user's decision, 2026-12-01, ticket 17).

Scripts need no browser. Each run is a process with no permissions in a container of its own, the
**apps runner**, which holds no secret, session or household data at rest. The apps server makes every
call a script asks for, with the checks it applies to a page.

In a check, nothing is turned on and nothing is sent. The check runs the script in the real runner and
reports what it would have sent.

## User Stories

### The person using an app

1. As a household member, I want an app to tell me when a sensor passes a value, so that I need not keep the app open.
2. As a household member, I want an app to tell me when a public page changes, so that I need not keep visiting it.
3. As a household member, I want an app's open page to notify me too, so that something finishing on one device reaches all of mine.
4. As a household member, I want notifications from an app somebody else built to come to me and not to its author, so that the app works for whoever uses it.
5. As a household member, I want nobody else to receive my notifications, so that what the app read as me stays mine.
6. As a household member, I want to turn an app's notifications on with one tap in the app, so that it is as simple as it sounds.
7. As a household member, I want to decide for each app, so that agreeing to one says nothing about another.
8. As a household member, I want an app's notifications on the devices where I have WebChat's, so that there is one set of devices to look after.
9. As a household member, I want a device where I turn WebChat's notifications off, or sign out, to hear nothing of my apps either, so that it stops there at once and goes on elsewhere.
10. As a household member, I want the script to run for me only while I have a device to be told on, so that nothing reads as me for no reason.
11. As a household member, I want what the script saved for me deleted when I turn the app's notifications off, so that nothing of mine is kept unused.
12. As a household member, I want an app's notifications to stay turned on when my last device goes, and to continue on my next one, so that a new phone is no work.
13. As a household member, I want the app to say whether notifications are on, off or unavailable, or that WebChat's are on nowhere, so that I know why none arrives.
14. As a household member with WebChat's notifications on nowhere, I want the app to link to WebChat, so that its button does not just fail.
15. As a household member, I want a notification to start by saying that it is an app's, then with the app's name, so that none can pass for WebChat.
16. As a household member, I want a tap to open the app at the place the notification is about, so that I land on what changed.
17. As a household member, I want a tap to leave WebChat's window where it is, so that opening an app loses me no chat.
18. As a household member, I want a newer notification on the same subject to replace the older, so that a moving value does not fill my screen.
19. As a household member, I want a limit on how many notifications an app may send me a day, so that a broken app cannot flood me.
20. As a household member, I want signing out of WebChat on a device, or revoking its session, to end its notifications, so that a phone I gave away hears nothing.
21. As a household member, I want the script to continue on my other sessions when one ends, so that losing one device does not stop the rest.
22. As a household member, I want notifications to survive a restart of the server, so that I need not turn them on again.
23. As a household member, I want an outage to delay a run rather than turn anything off, so that an outage is never taken for a sign-out.
24. As a person turning WebChat's notifications on in a shared browser, I want it to be mine from then on, so that it never shows the last person's.
25. As a person who loses access to an app, I want its script to stop reading as me and its notifications to end, so that closed means closed.

### The author and the building agent

26. As an author, I want to ask for "tell me when X changes" in plain words, so that the agent chooses what to compare and how often.
27. As the building agent, I want to name a script and an interval in the app manifest, so that the timer needs nothing else.
28. As the building agent, I want a bad path or interval refused on every way a manifest is written, so that I fix it in one go.
29. As the building agent, I want publishing to refuse a script that is missing, empty, a link, not text or too large, so that a broken script is never served.
30. As the building agent, I want the script to have the page's read calls with the same arguments and results, so that I learn one library.
31. As the building agent, I want to fetch a granted public origin without CORS, so that an ordinary page can be followed.
32. As the building agent, I want small JSON state for each viewer, so that a script can tell a change from a first look.
33. As a household member, I want what notifies me to be decided by code and never by a model's reply, so that the same change always tells me the same thing.
34. As the building agent, I want to learn that code decides when to notify, on a page too, so that I never let a model's reply decide it.
35. As the building agent, I want a refused call to answer the tools' envelope, so that the script can handle it as the page does.
36. As the building agent, I want to learn that a background script changes nothing, so that I do not build an app around a write.
37. As the building agent, I want to learn that a tap is the only consent, so that I never turn notifications on as the page loads.
38. As the building agent, I want to learn that there is no DOM and that no page's JavaScript runs, so that I choose a source a script can read.
39. As the building agent, I want to learn that a script is one file with no imports, so that I do not split or bundle it wrongly.
40. As an author, I want a failed run in the app's errors, so that the agent can see why notifications stopped.
41. As an author, I want only the served commit's script to run on the timer, so that work in progress never notifies anyone.
42. As an author, I want a publish or a rollback to change the script that runs next, so that it always matches the app served.

### Checking

43. As the building agent, I want a check to run the script in the runtime that will run it, so that passing means it works.
44. As the building agent, I want it run from empty state and then from what that run saved, so that I see one that notifies on its first look or with no change.
45. As the building agent, I want each run's console, error and would-be notifications reported, so that I can fix it without waiting for a timer.
46. As the building agent, I want the page's switch and notifications mocked and listed, so that I can assert on them.
47. As an author, I want a check to turn nothing on and send nothing, so that checking notifies nobody.
48. As the building agent, I want each run's time beside its limit, with a warning near it and a failure past it, so that a slow script is found before it is published.

### Security and the deployment

49. As an owner, I want a shared app's script held to the reach I approved, so that running in the background widens nothing.
50. As an owner, I want a script to talk only to outside origins I approved, so that it can send data nowhere a page could not.
51. As a member, I want the author never to see my saved state, console output, notifications or error messages, so that running another member's app does not show them my data.
52. As the operator, I want agent-written code never to run beside secrets or stored data, so that escaping the runtime finds neither.
53. As the operator, I want one household's script unable to read another's script or state, so that the shared runner is no way between them.
54. As the operator, I want a script that loops, hangs or uses too much memory stopped without stopping others, so that one app cannot break the rest.
55. As the operator, I want sends and fetches to reach only public addresses, so that no app reaches the LAN, the host or the deployment.
56. As the operator, I want scripts run one at a time, and their length, output and calls bounded, so that the load is predictable.
57. As the operator, I want a suspended household, or one with the `apps` feature off, to run and send nothing, so that its standing holds here too.
58. As the operator, I want the deployment's existing push keys used, so that there is no new secret to manage.
59. As the operator, I want deleting an app to delete who turned its notifications on and what its script saved, so that nothing outlives it.
60. As a household member, I want another household's slow scripts to delay mine as little as possible, so that my alerts stay on time.
61. As the operator, I want a script that keeps running out of time to run less often, so that a stuck one does not use up the runner.
62. As the operator, I want to see on the dashboard how long runs take and how late they start, so that I know when one runner is no longer enough.

## Implementation Decisions

### Recipient and consent

- The recipient is always the viewer whose page or run asked, on their own WebChat devices. No call names a
  recipient, device, address, key or list. A page's code is its author's, and a push subscription it handed over
  could be the author's own, so it is never taken from one (ticket 16).
- A button in the app is the only consent (the user's decision, 2026-11-30). App code could turn its notifications
  on without a tap, which the user accepted because it reaches only the viewer's own devices. `AppReach`, the
  owners' spaces page and the household's spaces section do not change. Fetching still needs its origin in `connect`, which
  an owner approves for an app space.
- Notifications belong to the published origin. On the preview, turning them on answers that they work once
  the app is published. A check's session is mocked (below).

### The manifest

- `background` is optional, with `script` and `everyMinutes`. `script` is a repository path judged as
  `instructions` is, but for a `.js` file. `everyMinutes` is a whole number from 5 to 1,440. An unknown
  field refuses the manifest.
- The script is read from the served commit at each run and is never served for it. Publishing checks the
  file itself. An app without `background` can still notify from its page.
- An older apps server refuses a manifest naming `background`, so after a rollback of the server an app
  published with one does not open until the server moves forward again.

### The client library

- The page gains `apps.notifications.enable()`, `.disable()` and `.status()`, and
  `apps.notify({ title, body, path, tag })`. Refusals are thrown with the tools' envelope and reported as
  other failed calls are, never with a notification's text.
- A script has the global `apps` with the page's reads, `apps.notify`, `apps.fetch(url)`, `apps.state.get()`,
  `apps.state.set(value)`, `apps.settings.get()` (what its person picked in the app's page, which alone saves it: ticket 19) and
  the errors they throw. It has no `apps.ask`, no write calls and no `notifications` member.
- `path` is an absolute path on the app's own origin and never another origin. Title, body, tag and path are
  bounded so that the encrypted message fits well within the push sender's single 4 KB record.
- `enable`, `disable` and `status` take nothing, and answer `on`, `off`, `unavailable` or `webchat`. `webchat` means
  that WebChat's notifications are on on none of their devices; `enable` then turns nothing on.
  `apps.notifications.webChat` is a path on the app's origin that redirects to WebChat.
- WebChat's worker shows the notification, whatever WebChat has on screen, and a tap opens the app in a window
  of its own. The app's worker handles no push and its page makes no subscription. The server writes everything
  shown: its own label and then the app's name start the title (a name is its author's word, so it is never first), the tag is the app's own, and the address is the app's with the `path`
  it judged. A worker from before still shows the title and body.
- The new endpoints are POSTs from the origin's own pages only, settled exactly as a read: the viewer before
  the app, then the one 404. They are never cached, by the worker or anything else.

### One judgment of access and reach

- Deciding who may open an app, which commit is served and how the approval narrows it moves from the page
  handler into one module. Pages, reads, writes, asks, reports and background runs all use it, so a run
  cannot drift from a page. That step changes no behaviour.
- A run forwards its reads to the agent's app call route, as a page's are, with the served manifest's narrowed
  `reads` and the viewer's `apps` assertion. The agent's route and its rules do not change.

### Who a run acts for

- **That somebody turned an app's notifications on, and the devices they are told on, are kept apart.** The first
  is the apps server's: the person, for each app. The devices are WebChat's own, in its store, each with the
  accounts session WebChat was signed in on there. **The stored record alone opens nothing.** This keeps the
  rule that made app sessions live only in memory.
- Each run and each send renews such a session through the apps server's existing renewal. Its verified
  answer must name the same person and the same session, and its fresh assertion is the run's proof.
- A run needs one living session of the viewer's devices. A device is told only while its own session lives,
  and one with no session recorded is not told.
- Nobody, another person or another session removes that device from WebChat's store, as does its push service
  saying 410, as WebChat itself would. It is only ever removed as that person's, and never because of an app. A
  suspended household or an outage skips and keeps it.
- Access is then judged afresh. A confirmed closed app turns its notifications off for that viewer. Anything unreadable,
  WebChat's store included, skips the run, **including for the author**, whose page would open. A refused spaces
  read also skips it. Having no device ends nothing.
- The household's `apps` feature must be on for a run or a send. Today, turning it off refuses asks and leaves
  open pages working, and the apps server has no view that says so. The accounts service gains a narrow view of
  that one switch, which the apps server alone reads on the viewer's assertion. It is kept and refreshed as the
  spaces view is. Off or unreadable skips the run or send and removes nothing. Pages do not change.
- Access and session are checked again before a send, since a run may outlast a sign-out or an unsharing.
  After that, the choice and the devices are read again, so one that went meanwhile is not told.

### The apps runner

- One new container with a launcher, which starts one Deno process a run. The launcher is itself a small Deno
  program, so the image holds one runtime and the repository gains no crate. The image is built from a directory
  of its own beside the checks' browser's, with no .NET in it. Deno is pinned by exact version and digest (2.9.8
  was probed). The launcher is granted only what starting scripts and listening need. A script runs with no permissions, prompts, remote or npm modules, configuration file or
  inherited environment.
- **A script is never a file, and no run's data is written to disk.** A fixed bootstrap in the image gets the
  script over standard input and evaluates it as the body of an async function. Deno loads a module's static
  imports, and dynamic imports written as literals, **without asking its read permission**. A script run as a
  file with no permissions read another script, another JSON file and the password file (prototype,
  2026-11-30). Through the bootstrap, static imports were a syntax error, while a dynamic import and a worker
  of a file were refused. This rule must not be relaxed to support modules.
- The script reaches the launcher only over standard input and output, as JSON lines. The apps server dials
  the launcher with one connection a run, so the connection says which run it is, never a field the script
  wrote. Assertions, cookies, session ids, push endpoints and addresses never enter the runner.
- Whatever comes from the runner is untrusted. Messages are strict and bounded, only known operations are
  accepted, and calls, output and console lines are counted and capped. The script shares its process with the
  bootstrap, so no check in the bootstrap counts as security.
- A run has a wall-clock deadline of **5 seconds** (the user's decision, 2026-12-01; first 30), its waits included, ending in a
  kill. The launcher's own 30 seconds stays as a backstop. A worker left open keeps the process alive,
  so a script finishing its work does not prove the process ended. The server's disconnection kills it too.
- **Each call has 3 seconds** from when the script makes it, then the script is refused `timeout`. Four are answered at once. A read may otherwise wait 30, and a script
  could never catch one. So when a service stops answering, the script gets an error it can handle.
- The launcher says how long a script ran, from when it was sent to a ready process, so a slow start is not the script's.
- **Memory:** the JavaScript heap has a 64 MB limit, which does not cover typed arrays or WASM memory. Both
  passed 384 MB in the prototype, where it stopped. The container's memory limit is therefore the bound. A
  script's process is made likelier than the launcher to be chosen when memory runs out.
- **The runner runs one script at a time** (the user's decision, 2026-11-30). It was first built to run four at
  once under one limit. There the kernel sometimes also ended the ordinary script beside scripts exhausting
  memory through workers: once within four rounds of the gate test and once in 103 of a probe. One at a time, no
  other script is there to be ended, or to be read under `/proc`. The launcher itself refuses a second
  run while one is running, until that script's process has ended.
- **The first ticket is a gate.** It must show, repeatedly, that a script exhausting memory through the
  JavaScript heap, typed arrays, WASM memory or workers leaves the launcher running, and that the next script
  runs normally straight after it. If it cannot, everything that needs the runner stops and the user chooses the runtime or isolation
  again. The shared access module, the dialler, page notifications and their part of a check do not need it and
  may go on (the user's decision, 2026-11-30).
- The container is hardened as the checks' browser is: no secret, setting, volume, published port or
  capability, a read-only filesystem and no privilege gain. It also has memory and process limits. Its
  network is internal, shared with the apps server alone, and is not the browser's.

### The timer

- Each viewer who turned on an app with a served script has a next run, offset so that runs are
  spread out. **It is worked out, never stored**: each has a place of its own in the interval, always the same, so
  runs stay spread after a restart. Runs of one viewer and app never overlap. Ticks missed while the server was down or busy are not
  made up.
- **A poller works through the due runs one at a time, and households share the runner's time** (the user's decision,
  2026-12-01; first they took turns, whatever each turn cost). The next run is from the household that has used the
  least, so a slow script mostly delays its own. Where two have used the same, they take turns. A run costs what it held the runner for. A household that
  had nothing waiting has saved nothing up, so it can't take over. It owes at most what its own last run took,
  and one not seen before waits for no more than one run of another's. Once nothing is waiting, what came due meanwhile included, all
  are level again, so nobody owes time that nobody was waiting for.
- A check's runs go ahead of the timer's, since somebody is waiting, but stop no run already under way, and are
  charged to nobody. A due run waits its turn, and a viewer and app have at most one waiting. At the
  5-second deadline, about 60 runs fit in 5 minutes at worst, less what starting each one takes. Time comes from the server's injected clock.
- **A script that keeps running out of time runs less often** (the user's decision, 2026-12-01), for that app and
  viewer alone. From its second time-out in a row, its wait doubles, up to a day. A run that ends normally
  or another served commit puts it back, as does a restart, since it is kept in memory. Any other end changes nothing. **A time-out that lost half a call's time or more
  (1.5 of its 3 seconds) to one call with no answer does not count**: an outage must not leave alerts slow once it is over.
  A dead site can therefore go on costing its app's runs, which mostly delays its own household.
- **How the timer keeps up is on the dashboard**, on a Background page. Each run that ran publishes its app, how it ended, how long
  it held the runner and how late it started, for its household. It never says whose run it was or what it read.
  **Several runners at once wait until that page shows the need** (the user's decision). Each would still run one script at a time.
- A failed run keeps the state as it was and waits for its next tick. State is saved only when a run ends
  normally, so a killed script leaves no half-made comparison.
- A notification counts toward its limit once the server accepts it. If no device took it, the script's call
  fails, so the script can leave its state unchanged and try again at its next run. **Each device's push has 2 seconds from a script (15 from a page), and
  if any took it, the script is always told so**. A push service that takes one and answers later than that looks as if
  it took none, so a person with no other device would be told again at each run while that lasts, up to the daily limit. Otherwise one slow device would lose the
  script's state and repeat the notification at every run (found by ticket 17's review).
- The agent's viewer registry is let go after 2 idle minutes, so runs at least 5 minutes apart rebuild it each
  time. The timer's ticket measures that cost, and the 5-minute minimum is raised if it is too high.

### Fetching

- `apps.fetch` is a GET over https to an origin in the served manifest's `connect`, narrowed by the approval.
  It sends no cookie, credential or header the script chose, and answers the status, content type, text and
  final address. Time and size are bounded, and only text and JSON are returned. No page's JavaScript runs.
- **One public-only dialler**, in the apps server beside that rule, makes fetches and push sends (under the
  shared push sender), using the check browser's egress rule. A name is
  resolved once, every address must be public, and one of those addresses is dialled, never the name again.
  TLS still verifies the name. Automatic redirects and environment proxies are off.
- Each redirect of a fetch is judged again against `connect` and the address rule, up to a small limit.
- **A push endpoint is still a string somebody signed in posted**, to WebChat, so the apps server dials it the
  same way: public, no redirects.

### Writes and the assistant

- **A background script writes nothing.** The bridge has no write operation, whatever `writes` the manifest has.
- **A script cannot ask the assistant** (the user's decision, 2026-12-01, ticket 17: "a notification must always be
  triggered by something deterministic, not an ai turn"). It has no `apps.ask`, and that call is refused like any
  unknown one. It was built first (10), with the agent refusing changes in such a turn, and all of that has been removed.
- A page keeps `apps.ask`. Its code can't be stopped from notifying on a reply, so the skill says that code decides when to notify.

### Limits

- Page notifications are limited for each app session a minute. Page and background notifications together
  are limited to 300 for each app and viewer a day (the user's decision, 2026-11-30: one for each run at the shortest
  interval, and a few more). That count is stored, so a restart does not reset it.
- The size of a script, its 64 KB state, its calls and the time each may take, fetched bytes, output and
  deadline are bounded too. All are tunables in the apps server's own settings, not compose.
- A refusal names its limit. The skill's numbers are held to the shipped settings, as its others are.

### Storage and privacy

- Who turned notifications on, state and daily counts are kept beside the app's repository. They are never in the
  working tree, committed, served, listed on the mount or counted toward the quota, and they go with the app.
  Writes are atomic and made one at a time for each app, and none can bring back an app being deleted.
- A device has one owner in WebChat's store, the person who last turned WebChat's notifications on there.
- Turning an app's notifications off, or losing the app, deletes that viewer's state and their next run. Losing
  every device deletes neither, and nothing runs until there is a device again. The daily count stays until it
  expires, so turning notifications off and on does not reset it.
- Notification text, state, fetched content and endpoints never reach logs, metrics or the errors file. A run's
  metric names the app and its household, never the person.
- A failed run is an errors entry of a new kind, `background`. The author's own keeps its message and stack.
  Another member's is reduced to what a member's page error already shows, with no console output or text.
  Repeats of one failure are limited, so a short interval does not push other entries out.

### Checks

- A check's session is known by its own call token. Turning notifications on or off and `apps.notify` from
  its page are judged, then answered as mocked. Nothing is stored or sent. The server records these, not the page.
- A check of an app with a script runs the working tree's script twice in the real runner, as the check's
  person on its call token: first from empty state, then from the state the first run saved. That state is
  then discarded. It happens once a check, not once a viewport, within the check's deadline and limits.
- The report gains the page's mocked notifications and, for each run, how it ended, its console, its error and
  its mocked notifications. The summary lists failures and mocked notifications. A script that fails or is
  stopped makes the check exit 1, as a failed assertion does. A refused call that it handles does not.
- **Each run's time is shown beside the limit** (the user's decision, 2026-12-01). From four fifths of it there is a warning, and the check
  still passes. A run that reaches it is stopped and fails the check, which names the limit and the calls it was still waiting
  on, so a script that was not the slow part is not "fixed".

### Deployment, teaching and vocabulary

- The apps server gets the deployment's existing push keys, as WebChat and Sugary have them, and reads WebChat's
  devices from the Redis it already uses. Without either, status answers unavailable and nothing is told.
  Without the keys, no script runs on the timer. The runner's
  address is a compose entry. Without it, page notifications still work and scripts do not run.
- The apps skill teaches all of this. Its budgets were raised to what was measured as each ticket added to it, with the
  reasons beside them. No ADR is written unless the user asks for one.
- The glossary gains **Background script** and **Apps runner**. Its "Built app" entry still says that an app
  changes nothing, which app writes made untrue, so that is corrected too.
- The apps rules gain the contracts above, above all that a script is never a file, what a run acts on, and
  the one public-only dialler.

## Testing Decisions

A good test drives a service through the surface its callers use and asserts what they see: answers and
envelopes, what reached the push sender, what the mount and the check report show, and which processes are
still running. It inspects no internal type and waits for a condition, never a fixed time. Every test talks to
`FakeOpenRouter`, and none spends money. The user agreed these seams on 2026-11-30, including that the apps
server's tests use **the real runner container**, never a fake runner. Those tests need Docker, as other
integration tests do. One runner container is shared where tests allow it, and its effect on the suite's
roughly 90 seconds is measured.

1. **The apps server over HTTP and MCP, in process: the main seam.** It has a fake clock, stand-ins for the
   accounts service and the household's spaces, a recording push sender and the real runner. A test turns
   notifications on, moves the clock past the interval and looks at what was sent. It covers:
   - the manifest and publish refusals, and that a publish or rollback changes the script that runs;
   - only the viewer being notified, on their own WebChat devices, a page that names an address being refused, the limits, and a
     restart on the same volume;
   - ended, mismatched and unreachable sessions, suspension, the feature being off, unsharing, a narrowed
     approval, and unreadable or refused spaces, for a member and for the author;
   - reads, state kept only after a normal end, no overlapping runs and no made-up ticks;
   - fetches outside `connect`, redirects off it, and fetch or push addresses that are private or that resolve
     to both public and private ones. The network is a stand-in, as in the egress tests;
   - an author's and a member's failed runs, with no text in the errors, logs or metrics;
   - a check in real Chromium and the real runner that turns nothing on, sends nothing and reports both runs.

   Prior art: the apps reads, writes, spaces, publishing, runtime error and check tests, the egress tests, and
   Sugary's push and reminder tests.
2. **The runner's connection, against its real image: the one new seam.** It covers:
   - network, file, environment, subprocess, FFI, signal and worker access, each refused;
   - **static, JSON, text, literal dynamic and worker imports of a file that exists**, none of which may be
     read. An absent file would pass for the wrong reason. The same imports are tried from inside a `data:`
     module and a `data:` worker. The launcher shares the script's user id, so they are also aimed at its
     standard input and environment under `/proc`;
   - an endless loop, a worker left open, a disconnection, and too much output or malformed messages;
   - a second run while one is running, which is refused and leaves the first alone;
   - the memory gate: each kind of memory use, repeated, with an ordinary script straight after each. It must
     finish with the right answer, on the same launcher.

   Each test asserts why a process ended and that the misuse really happened, so neither a script that failed
   to start nor a watcher that measured nothing can pass.
3. **Real Chromium.** An app's page asks the browser for nothing, names nothing, and its link leads to WebChat. On
   WebChat's page, its own worker is given an app's push through DevTools, and shows it under the app's name
   beside a conversation's. Full Chromium is needed because the headless shell denies notifications. Prior art:
   the apps serving browser tests and the WebChat push test. A browser test cannot tap a notification, so the
   tap is tested through the worker's handler and by hand on a phone.
4. **The deployment conformance tests** hold the runner's hardening, limits, pin and network, the push keys
   given to the apps server, and that nothing else joins the runner's network.

There was a fifth, the agent's app turn, which went with the script's `apps.ask` (ticket 17). How a slowed script's wait grows and how
time is shared also have unit tests of their own, and the dashboard's page follows its other pages' tests.

The skill tests hold every new name, code and number to the code. The public-address rule, the manifest and
the error reduction keep their existing unit tests and gain cases.

## Out of Scope

- Notifying anyone but the viewer, including the app's author or everyone in an app space.
- An owner's approval or switch for notifications, or a list of who has them on.
- Background writes, and asking the assistant from a script.
- Several runners at once.
- One run for a whole app, shared by everybody who turned it on (the user's decision, 2026-12-01: each run stays one person's).
  What a run reads is that person's, so one run would send what it read as one of them to the rest. An app
  stays in one household, so it would also save little.
- Instant events. A sensor alert can be up to one interval late, and watches and schedules do not deliver to
  an app. A page can still create either, and it answers in a chat as today.
- Notifications the page sets for a later time.
- Following pages that need JavaScript, a login or a request other than a GET, and reading a page as a DOM.
- Imports, npm packages or several files in a script.
- Running the preview's script on a timer.
- Running scripts in a household's sandbox.
- Sounds, buttons, pictures or replies in a notification, and delivery by Telegram or voice.
- Judging the push addresses WebChat and Sugary send to themselves. They send to an endpoint the browser supplied without
  judging its address. Their pages are ours, but a signed-in person can post any address. That gap exists
  today, and the dialler here could later close it.

## Further Notes

- **The user started the build on 2026-11-30**, with `/implement app-notifications`. Nothing is deployed without their
  approval, and 15 is theirs.
- **The user decided**: the person using the app is the one notified; their own consent is the only one, at first the
  browser's permission and since ticket 16 a button in the app; WebChat's own notifications carry an app's,
  and a tap leads into it; 300 a day from an app to a person; each app decides its own triggers, through a background script; and the test seams. They
  doubted that a browser was needed, and it is not.
- **On 2026-12-01 the user also decided** what ticket 17 builds: "a notification must always be triggered by something deterministic, not an ai
  turn"; 5 seconds for a run; a check that warns close to that and fails past it; slowing a script that keeps timing out;
  sharing time; and the dashboard's figures.
- **Not confirmed one by one by the user**, who approved the tickets built on them: Deno and a new container; the 5-minute minimum; no background writes; no
  notifications on the preview; every limit but the one on notifications a day; and the new view of the
  `apps` feature. Nor, since ticket 16 and the second review:
  - every app's notification starting with "App · ", and showing WebChat's icon;
  - a run that ends before its calls are answered failing, in `./check` too;
  - who turned an app on, and what its script saved for them, being kept when their last device goes;
  - a push service's 404 no longer removing a device (only its 410 does, as in WebChat).

  Nor, since ticket 17:
  - "close to the limit" meaning from 4 of its 5 seconds, and 3 seconds for each call, and 2 for each device's push;
  - how a slow script is slowed, what puts it back (a restart does too), an outage not counting, and half a call's time being what tells one;
  - a household that comes back owing at most its last run's time, so its next run may wait for several of another's quick ones;
  - pages keeping `apps.ask`. A page's code can't be made to decide without it, so the skill teaches that.
- **Consent covers later scripts too.** It was first decided before background scripts were, so the user was asked
  again and kept it (2026-11-30). Turning on an app's notifications also allows the scripts it publishes later,
  with no new approval by the viewer or an owner, as new page code needs none. They stay within the approved
  reach.
- **Tickets 01 to 14 and 16 are built (2026-11-30), and 17 (2026-12-01)**, on the branch `app-notifications`. 15 is the user's phone pass. Each ticket's Comments say what
  was built, measured and found. What changed from this spec on the way:
  - **The next run is worked out, not stored** (06), so no run time is kept or deleted.
  - **A script's `apps.ask` was built (10) and then removed** (17), with all that only served it, including the agent's
    refusal of changes. The agent's files are as they were before this branch.
  - **XML is fetched** as well as text and JSON, so a script can read a feed (09).
  - **How a run ended must be one of the launcher's own words** (11), and **a stack is cut before it is read**.
  - **A check's two runs hold one turn with the runner** (13).
- **What the code review found (2026-11-30).** As first built, an app's page gave the server the push subscription its
  notifications were sent to. Nothing showed that it was the viewer's, so app code could give the author's and
  have what the app read as each viewer pushed there. The user chose WebChat's notifications instead (ticket
  16). Comments in 03 to 06, and in later tickets that mention devices or the prompt, describe the first design.
  - **App code cannot add a device to WebChat as its viewer.** The app's content policy blocked every attempt from its
    page. In Chromium with that policy switched off, a real app page still reached the chat hub without the
    session cookie (`SameSite=Lax`, another site), and was refused. WebChat's own page was let in. The hub
    checks no `Origin`, so this rests on the cookie and on the apps domain being another site.
  - **A run that failed after its script returned was counted as done.** How its process ended now decides.
  - **So is a run that ended before its calls were answered**, found by a second review.
  - **Half of a character** (a string cut through an emoji) broke a run. It is refused in a call and replaced
    in a log or an error.
- Prototype figures (2026-11-30, this machine, a container with no network or capabilities and a read-only
  filesystem): an empty script took 10 to 16 ms from start to exit over 6 runs, and a near-empty one used
  28 MB of memory. The Deno image is 161 MB, against 1.44 GB for the checks' browser. These were
  measured by running scripts as files, so they are measured again through the bootstrap.
- **The gate passed on 2026-11-30**, in 6,060 rounds with one script at a time. It took more than a container
  limit: an exempt launcher, a wait for the last script's memory, and a script sent only to a process that is ready.
  Ticket 01 has the results. Through the bootstrap, an empty script takes about 19 ms and a near-empty one 35 MB.
  **It was not the deployment's case**, where the runner is the first to read Deno. There a script out of memory was never
  ended, so the launcher now also keeps Deno's own files in memory, which the container's limit counts (ticket 18).
- **What the prototype did not prove.** In both runs of a fast typed-array hog in a 512 MB container, the
  kernel killed the hog, and the ordinary script and the launcher survived. Two runs of one kind of hog are
  not enough. A watcher in the launcher, reading each process's memory, was **not** tested: its reads failed
  and the prototype hid the errors. A 256 MB data-segment limit does not work, because Deno cannot start.
- Deno's permissions are enforced inside its own process. The container is the wall, and what makes an escape
  worth little is that the runner holds no secrets and no data at rest. Every household's
  scripts pass through it, one at a time, so someone who escaped and stayed could reach later ones. Separate
  containers for each household would close that, at a cost this spec does not take on.
- The browser was considered first because checks already have one. A script needs no page, and a Chromium
  for each run would cost far more. What is given up is the DOM and pages that need JavaScript.
- The user's two examples were a Home Assistant sensor and a change on a public page. The phone pass at the
  end uses both, with an app somebody other than the person notified built.
