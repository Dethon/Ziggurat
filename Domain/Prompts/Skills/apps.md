---
name: apps
description: Built apps under `/apps` — a page or home-screen app showing the household's data ("an app with my glucose today and what I ate"), or telling whoever uses it when something changes ("an app that notifies us when this page changes"): making one, changing, checking, publishing, rolling back, renaming or deleting it, or finding why it broke. Not a request to be told or reminded that asks for no app. The app.json manifest, client library, background script, builds, ./check, ./publish, ./rollback and the errors file.
# 130 since an app can tell whoever uses it: without it a request for one that notifies loads nothing, and without
# its last words one to be told, with no app in it, loads this beside its own skill (measured 130 on 2026-11-30).
description-budget: 130
# Everything an app takes, from the manifest to its errors, paid once by a conversation that builds
# one: the apps server serves no prompt section, so nothing about building an app is standing. 1650 since
# the page's policy loads only the pinned packages (a bundled build is the way) and a member's errors arrive
# reduced: both change what the agent does, so both are taught. 1700 since a build left its old bundles to
# publish and imported the library a bundler cannot resolve, and since a check's refused reads are reported
# apart (measured 1,697 on 2026-11-25). 1730 since an app names its own icon, and an agent wrote a manifest
# of its own that no browser read. 1750 since a check shows the icon as it installs, which two agents
# had built a venv to rasterize. 1840 since an app asks its assistant: the call, its instructions file and
# its error, which no other text teaches (measured 1,836 on 2026-11-26). 2470 since asks are taught whole:
# the manifest's instructions, servers and model, strict schemas, images, follow-ups, every code an ask
# answers and the cap, and checking an app that asks, each of which an agent would otherwise learn from
# a failed ask, and that a failed ask still counts, so a page retrying in a loop drains the cap (measured
# 2,490 on 2026-11-26). 2530 since writing a schedule or a watch is refused in an ask, which an agent
# would otherwise build an app around, and a schema the provider refused is no retry but a fix (measured
# 2,524 on 2026-11-26). 2600 since a check's page was learned by trial over a build's rounds (a fresh
# browser per viewport, assertions sharing one page, a reload ending one), assertion files were moved out
# of checks/ to run one, and the page an assertion drove to was never seen (measured 2,596 on 2026-11-27).
# 2730 since an app writes: the manifest's writes, its pattern rule and apps.run, which no other text
# teaches (measured 2,729 on 2026-11-28). 2800 since an app creates, edits, removes and moves files too:
# the four calls by the tools' own arguments and a move's two covered ends, which no other text teaches
# (measured 2,792 on 2026-11-28). 3120 since writes are taught whole: patterns matched by case, a covered
# directory going whole, the schedules' and watches' patterns and that they fire as the viewer, content a
# string, an edit's objects, the bounds and the rate, a check's mocked writes (report.json, apps.writes and its
# asks') and a failed write in the errors, each of which an agent would otherwise learn from a refused or
# misread write (measured 3,118 on 2026-11-28).
# Held at 3120 since smoke pass 23: that a check's writes leave the household unchanged (a build fought it over six
# checks) and that a page's schedule or watch answers in a new chat (two told the person it came back here), paid
# for by the errors paragraph's wording and its repeated fix-check-publish line (measured 3,119 on 2026-11-29).
# 3400 since an app notifies whoever is using it: the calls, each word they answer, that only a tap turns them
# on, where WebChat's come in, and its bounds, each of which an agent would otherwise learn from a button that
# did nothing on somebody's phone (measured 3,394 on 2026-11-30).
# 3470 since notifying is bounded and may be refused for now: without the limits an agent would design an app
# that spends somebody's day in its first minutes (measured 3,468 on 2026-11-30).
# 3540 since a check mocks notifications: what its page is answered and what the report and an assertion show of
# them, which an agent would otherwise read as notifications that never came (measured 3,535 on 2026-11-30).
# 3830 since an app works while it is closed: its background script's fields and bounds, whom it runs as, and that
# it is one file with no imports, page, network or writes, each of which an agent would otherwise write one around
# and learn of from a notification that never came (measured 3,829 on 2026-11-30).
# 4020 since a script remembers: without state, its first look and telling before remembering, an agent writes one
# that notifies at every run, or never again after a push that failed (measured 4,013 with a run's call limit, on 2026-11-30).
# 4170 since a script fetches public pages: that no page's JavaScript runs and no login is sent, what it answers and
# its bounds, without which an agent reads an empty shell as a page with no news (measured 4,170 on 2026-11-30).
# 4320 since a script asked the assistant, which it no longer can (2026-12-01): what takes its place is that code
# decides when to notify, or an agent lets a model's reply decide.
# 4370 since a script's failed run is in the errors: how it ended and that each failure is there once a day, or an
# agent reads its absence as a script that works (measured 4,369 on 2026-11-30).
# 4510 since a check runs the script twice: what the two runs show and what makes it exit 1, or an agent publishes
# one that tells at every run (measured 4,509 on 2026-11-30, when their asks were taught too).
# 4640 since it says how to choose what a script reads and compares, and its interval, or an agent compares a whole
# page and tells at every run (measured 4,633 on 2026-11-30, and
# 4,639 on 2026-12-01, once its notifications went through WebChat and a call left unanswered failed the run).
# Held at 4640 since a run has 5 seconds: what the limit counts, each call's own, how to stay under both, that a
# check times each run, and that one that keeps running out of time is slowed, or an agent publishes a script that is
# ended at every run. The asks' text paid for it (measured 4,635 on 2026-12-01).
# 4670 since a check may never reach what tells: a model published an app whose notify was refused, which threw at
# the one run that had something to tell and in no check (measured 4,667 on 2026-12-01).
# 4690 since a steady sensor looks old: a model took one for dead and told nobody of a room that had stayed hot
# for minutes (measured 4,690 on 2026-12-01).
# 4980 since each viewer has settings of their own, which the page saves and the script reads: a model building an
# app whose viewer sets the level could not tell how the script would learn it, and built one that notifies nobody
# itself. With the file a check starts from, or every check of a script that waits for them stops there
# (measured 4,976 on 2026-12-01).
# 4995 since a publish refuses a model the agent may not switch to: the line taught that such a model fell back
# to the agent's own, and a published app's asks ran on another model with nothing said (measured 4,991 on 2026-12-08).
# 5150 since a suite grew to its check's whole 5 minutes: an agent ran all of it twice after every change, an hour of
# checks in an afternoon, and one file that left another mode on had half of the suite test that mode alone, passing
# (measured 5,143 on 2026-12-17). 5210 since a check runs files several at once
# (measured 5,196 on 2026-12-17). 5230 since a
# game's test hook drew a whole 3D model for every position an assertion read, and its suite could not fit
# (measured 5,216 on 2026-12-17).
# 5360 since an app with dependencies is tested and built in a sandbox copy by two commands the image ships
# (app-run, app-build), its source in /apps alone: every app on prod is edited there, and the one copy an
# agent kept beside an app as its source went 86 files stale in two days. What they do with what a command
# changes, what stays in the copy and what stops a run are taught, or a fix made where a test ran reads as
# a refusal to build (measured 5,356 on 2026-12-20).
# 5425 since a check runs the files that have not passed as they are (--failed): 39 commands on prod ran to a
# check's whole deadline in nine days, and after each fix an agent named the files to run again by hand or ran
# them all; and that it knows nothing of what an edit broke, or one publishes on it alone (measured 5,421 on 2026-12-20).
# 5480 since an app keeps notes a later conversation reads first: two of eleven apps on prod had any, both
# unprompted, and the largest (388 files, 81 publishes) none (measured 5,473 on 2026-12-20).
# 5570 since a check refuses its page's calls (--refuse): a check's household always answers, and most of what
# eleven apps on prod reported was a refusal left unhandled or a null read where an answer was expected, first
# seen on somebody's phone; with what runs under it and what fails it, or an agent runs a suite that fails
# whole (measured 5,564 on 2026-12-20).
# 5750 since a sound is listened to: no check hears one, and a model that can gave 410 attacks of a game new sounds and
# published them on their levels and passing tests, the person the first to listen. With how it is rendered, that the
# two are joined and compared (whoever writes a sound down finds one alone good, the one the person refused too:
# SoundListener), and that one not played to the model goes to the person (measured 5,744 on 2026-12-28).
# 5830 since the working files go back to a published commit (./restore) and are compared with one (./diff): asked on
# prod for the last published state, an agent ran ./rollback, which touches no file, and said the files matched with
# nothing to tell it by (measured 5,822 on 2026-12-29).
# 5940 since each conversation changes files of its own, here and in the sandbox: a publish another one was quicker
# than is refused, and the way on, ./update and settling what conflicts, is nothing an agent would guess; nor is where
# to find what a person says they changed in another chat (measured 5,935 on 2026-12-30).
# 6140 since an ask may offer tools of its page's own: without them an app that wants a loop emulates one with a schema
# and a follow-up for every step, each counted against the cap; with what the model reads of each, the bounds of a loop,
# and that it may ask the person something, which nothing else says of an ask (measured 6,130 on 2026-12-30).
body-budget: 6140
served-by: mcp-apps
claims:
# The trigger claim: a request of this kind loads the skill (AppScenarios).
- apps.loads-for-an-app-request: A request to build, change, check, publish, roll back, rename, delete or debug a built app loads the apps skill before /apps is touched.
- apps.a-sound-is-listened-to: A sound made or changed in an app is rendered and read with file_read before the app is published.
---

A built app is static files in a git repository at `/apps/<slug>/`, served on an origin of its own. It reads and writes the household as **whoever is viewing it**, never as you.

A later conversation knows an app only by its files. Keep a `README.md` at its top: what the app is for, how it is built and checked, what was decided and why (nothing about a person: a root that is the repository serves it). Read it before changing an app.

### Making one

1. `domain__filesystem__text_create` at `/apps/<slug>/app.json` creates the app (a slug is lowercase letters, digits and hyphens, at most 40). A refusal names every broken rule; fix them all in one write.

   ```json
   {
     "name": "Glucose today",
     "shortName": "Glucose",
     "accentColor": "#2f7d6d",
     "description": "Today's glucose beside what I ate.",
     "reads": ["/sugary"],
     "connect": ["https://api.open-meteo.com"]
   }
   ```

   `reads` are the mount points the page may read; `connect` the bare https origins it may fetch, and no others. `root` is the served directory (default the repository root; `dist` for a build). `shortName` (12 at most) labels the home-screen icon; `icon` the path it serves its own SVG icon at (a slash, then its file under `root`), else one is drawn.
2. Write the pages under the root, `index.html` the entry: HTML, CSS and ES modules. The server adds the web manifest (never write one), icon, service worker and client library to every page.
3. Check, look, fix, check again.
4. `./publish` and give the person the link it answers.

### The page's limits

Scripts come from the app and pinned CDN files only: no inline script but an import map, no `onclick=` attributes; inline styles are fine. `fetch` reaches the app's own origin and the `connect` origins, no others; images those, the CDNs, `data:` and `blob:`.

Outside code is loaded from `https://cdn.jsdelivr.net`, `https://unpkg.com` or `https://esm.sh`, with an exact version in the URL and an `integrity` hash, or `./publish` refuses it:

```html
<script src="https://cdn.jsdelivr.net/npm/chart.js@4.4.1/dist/chart.umd.js" integrity="sha256-dEAdc43T4D7l37O2hBIQ/ixOrYqWDEARykugt4qf2PM=" crossorigin="anonymous"></script>
```

The hash is `sha256-` plus the file's `hash` in `https://data.jsdelivr.com/v1/packages/npm/<name>@<version>?structure=flat`; pin a file that list names (a `.min.js` it lacks is minified on the fly, with no listed hash). In a sandbox, hash the exact bytes instead. An import map gives every outside module its own `integrity` entry and maps no prefixes. Only pinned files and their own `name@version/` directory load; another package or version is refused, so pin a bundled build (UMD, or jsdelivr's `+esm` of a dependency-free package). Fewer libraries is better: a chart is a few lines of SVG.

### Reading the household

Every page has `apps` as a global (an unbundled module may `import apps from '/_app/apps.mjs'`; bundled code uses `globalThis.apps`: no bundler resolves that import). Each call takes the virtual paths your file tools take and answers their result:

- `apps.query('/sugary', sql, {maxRows})` → `{columns, rows, rowCount, truncated}`, each row an array in column order.
- `apps.read(filePath, {offset, limit})` → `{content, totalLines, truncated}`; `content` is numbered (`1: …`), as your reads are.
- `apps.blob(path)` → a `Blob` of the file as it is: `JSON.parse(await (await apps.blob(path)).text())` reads a JSON file.
- `apps.glob(basePath, pattern)` → `{entries, truncated}`; `apps.info(path)`; `apps.search(query, {directoryPath})` → `{results, totalMatches}`.

A refused read throws `apps.ReadError`, carrying `errorCode`, `message`, `hint` and `path`. Show it in the page as a sentence: `permission_denied` is a read this viewer or this app is not granted, `transient_dependency` a household server or this device offline, `authentication` a lost sign-in (reloading signs in again). Only reads and writes you would make unasked are served; one needing approval is always refused.

### Writing the household

`"writes": ["/ha/light.*/turn_*", "/timers"]` in app.json names what the page may change, as glob patterns matched case-sensitively: a slash and a mount's name written out first, never `/apps`; a mount alone covers everything under it. A schedule takes `/schedules/<agentId>/**` (your own directory), a watch `/watchers/**`. A covered directory goes whole: removing or moving it takes what is inside.

- `apps.create(filePath, content, {overwrite})`: `content` is a string, so `JSON.stringify` a `timer.json` or `schedule.json` (shaped as their skills say).
- `apps.edit(filePath, edits)`, `edits` a list of `{oldString, newString, replaceAll}`; `apps.remove(path)`; `apps.move(sourcePath, destinationPath, {overwrite})`, both ends covered. Each answers as its file tool does; a write's arguments are at most 64 KiB.
- `apps.run(path, args)` → `{stdout, stderr, exitCode}`: the action file at `path`, `args` its words as a list of strings, never a command line; a failing action answers, never throws.

Writes are real, on the preview too. A schedule or watch the page writes fires later as the viewer, answering in a new chat of theirs (not here) unless it names a `deliverTo`. A refusal throws `apps.ReadError` (with `operation`), as a read's; `rate_limited` is past 30 writes a minute in one viewer's session: write on a tap, never in a loop.

### Asking the assistant

Each ask is a turn of the agent that built the app, for the viewer, paid from the household's credit; it is in no chat and remembers only its own conversation. app.json declares:

- `"instructions": "asks.md"`: the markdown file (a path from the repository root, at most 16,000 bytes) the turn follows in place of your persona: a system prompt for a model knowing nothing else (what the app sends, what to answer, language, shape). None, no asks.
- `"asks": ["sugary"]`: the servers whose tools an ask may use, by configured name: a shared one's (`sugary`, `scheduling`, `timers`, `idealista`), the household's own by its own; none, no server's tools. Only calls never needing a person's approval run, and in an ask writing a schedule or a watch always does; the model is told any other was refused.
- `"model": "vendor/name"`: the model asks run on; `./publish` refuses one you may not switch to, naming those you may. None, your own.

`apps.ask(text, {schema, files, conversation, tools, signal})` → `{conversation, text}`, or `{conversation, value}` asked with a schema:

- `schema` is `{name, schema}`, a JSON schema the reply is held to strictly, its JSON the `value`. Meet strict mode or the provider refuses it (nothing here checks): every object sets `additionalProperties: false` and lists all its properties in `required`.
- `files`: images (JPEG, PNG, WebP, GIF), up to 4 images of 5 MB each; shrink photos, and use a model that sees images.
- `conversation`: an earlier answer's, to follow up within a day of its last turn (same app and viewer), its turns and images kept.
- `tools`: functions of the page's own that the model may call before it answers, for a loop the app defines: `{find: {description, parameters, run: async (args, {signal}) => ...}}`, `parameters` a JSON schema of an object (left out, no arguments). The model reads what `run` returns, a string as it is and anything else as JSON (32 KB at most), or the message of what it throws, which the errors file gets too. They run one at a time, in the order called, up to 5 minutes a call, so one may ask the person something. However many the calls, it is one ask: at most 16 tools and 50 calls. `args` are the model's words: check them, and have the person confirm what cannot be undone. A follow-up names its own again.
- `signal`: an `AbortSignal`; aborting stops the turn. An answer, or the model's next call, takes up to 2 minutes: show the wait.

A refused ask throws `apps.AskError`, carrying `errorCode`, `message`, `retryable`, `hint`, `reply` and `envelope` (the whole answer). Show it in the page as a sentence; ask again only if `retryable` (`transient_dependency`, `timeout`), once or on the person's tap, never in a loop: a sent ask counts even when it fails. `invalid_argument`: a malformed ask, or a schema the model's provider refused (fix it: the preview's `failure` says why); `permission_denied`: no instructions, or refused for this viewer or app; `invalid_reply`: the reply was no JSON; `conversation_expired`: ask afresh without it; `quota_exceeded`: the household's limit on this app (200 a day unless an owner sets another), free again at `envelope.freesAt`; `authentication`: reload to sign in.

### Each viewer's settings

What each person sets for themselves, kept for them on all their devices and shown to nobody else, you included; never a shared file or browser storage:

- `apps.settings.get()` → the JSON value they saved, null until then.
- `apps.settings.set(value)` replaces it whole (16 KB at most; null forgets it): save on a tap, what they changed laid over a fresh `get` (another device may have saved). It needs no `writes`.

A refusal throws `apps.CallError`, with `errorCode`, `message`, `retryable` and `hint`; `rate_limited` past 30 saves a minute. Turning notifications off keeps them; the preview has its own. A check saves nothing: each viewport, and both runs of your script, start from `checks/settings.json` (the value itself) if the app has it, else null.

### Notifying the viewer

A published app notifies **whoever is using it**, never anybody else, once they turn it on, on every device where they have WebChat's notifications, shown there as "App · <its name>". Not on the preview; a check mocks it.

- `apps.notifications.status()` → `on`, `off`, `unavailable` or `webchat`: WebChat's are on nowhere, so nothing arrives; link to `apps.notifications.webChat`, which opens it and turns them on.
- `apps.notifications.enable()` and `apps.notifications.disable()` answer likewise; at `webchat`, `enable` turned nothing on. A tap is their only consent, also to your script running as them: call `enable` only from a button, never on load; word it by `status()`.
- `apps.notify({title, body, path, tag})` → `{devices}`, how many were told: `title` at most 80 characters, `body` 240, `path` where in the app a tap leads, and a later one with the same `tag` replaces it.

A refusal throws `apps.NotificationError`, with an AskError's `errorCode`, `message`, `retryable` and `hint`: `not_found` is off or no device, so show `status()`; `transient_dependency` is nobody to be told just now. An app may tell one person 300 a day (`quota_exceeded`, free at `envelope.freesAt`), its page 10 a minute (`rate_limited`): notify of what they asked for, never in a loop. Turning them off or losing the app ends them; signing out, only there.

### Working while closed

A published app can watch something and notify while nobody has it open: `"background": {"script": "background.js", "everyMinutes": 15}` in app.json, `script` a `.js` file by its path from the repository root (100 KB at most), `everyMinutes` a whole number, 5 to 1440. The served commit's script runs at that interval **as each person who turned the app's notifications on**, and for nobody else; so the page needs that button.

Choose what it reads by where the value is: a mount in `reads` (a home sensor's `state.json` under `/ha`, through `apps.blob`; a log through `apps.query`), or a public page or feed in `connect`. Compare the one value that matters, never a whole page or a time that always differs, and leave a margin where a reading wavers. A home sensor's `last_updated` moves only when it changes, so an old one may be steady. Take the longest interval that still helps, since an alert comes up to one interval late, and later when others' scripts are waiting; what cannot wait is a watch.

A script is one file run as the body of an async function (top-level `await` works): no `import`, no npm, no page, DOM or storage, and no network of its own. It has the global `apps` with the page's reads (`read`, `glob`, `info`, `search`, `query`, `blob`; one answer 4 MB at most), `apps.notify` and their errors. It changes nothing: no writes, whatever `writes` says. **It has 5 seconds, waits included**, and 200 calls, and runs one at a time with everyone else's. A call with no answer in 3 seconds is refused `timeout`, so handle it. Read little and already filtered, make independent calls together (`Promise.all`); `await` every call (ending with one unanswered fails the run; one takes at most 1 MB as JSON), and a timer or worker left running is stopped as too long. A run that fails is in the app's errors, and tried again at its next time; one that keeps running out of time runs ever less often, down to once a day, until it ends as it should or you publish a change.

`await apps.fetch(url)` reads a public page or JSON from an origin in `connect` (a shared app's approved ones), even one no page may read across origins, and answers `{status, contentType, text, url}`, `url` being where it ended. It is a plain GET over https of that one address, with no login, cookie or header; no page's JavaScript runs, so look for the site's own JSON or feed where its text comes from scripts. Text, JSON and XML alone, 1 MB at most, through 5 redirects at most, each to an origin in `connect` too; never a private address. Refused as `apps.CallError`; a 404 is an answer, so check `status`.

**Code decides when to notify, never an assistant's reply**: a script cannot ask the assistant, and a page notifies of what its code found, not of an answer nor from an ask's tool. If what the person wants needs judgement, find a rule it can compare: a value crossed, an item added.

It remembers one JSON value per person (64 KB at most), theirs alone, kept only when the run ends without an error and forgotten once its notifications end for them: `await apps.state.get()` (null at first) and `await apps.state.set(value)`, refused as `apps.CallError`. Compare with it, so it tells a change and not every look; stay quiet on the first look; and `set` after `notify`, which fails when no device took it, so that the next run tries again:

```js
const { rows } = await apps.query('/sugary', 'select count(*) from meals');
const now = Number(rows[0][0]), before = await apps.state.get();
if (before !== null && now > before) await apps.notify({ title: `Meals logged: ${now}`, tag: 'meals' });
await apps.state.set(now);
```

What the viewer picks (a level, hours) is `await apps.settings.get()`, as their page saved it: each run's person has their own. Until they save some it is null, so go by the defaults the page shows. Keep what you read in the state too; a run that finds it changed is a first look.

`./check` runs the tree's script twice beside the page, published or not: first from empty state, then from what that run saved, so one that tells on its first look, or again with no change, shows. What tells may run in neither, whatever the settings: have an assertion `enable` and send the same `apps.notify`, which is judged as a real one. Both act as you read here, notify nobody and keep nothing; a run that fails, runs out of its 5 seconds or cannot be run makes it exit 1, a refused call the script handles does not. It says how long each took: from 4 seconds it warns, so make that script faster, and one out of time names the calls it was waiting on. Its summary has each run's ending, error, refused calls and mocked notifications; `report.json`'s `background` adds the console.

### Tests and builds (a household with a sandbox)

The app's source lives in `/apps/<slug>`: edit it there. `node_modules` is refused under `/apps`, so two sandbox commands work in a copy of the app in this conversation's workspace (`~/apps/<slug>`), remade from the app each time:

- `app-run <slug> <command>` runs the command there (`npm test`, `npm install <package>`) and copies what it changed back into the app.
- `app-build <slug>` does so with `npm install && npm run build` (or the command after the slug) and brings back the build (`"root": "dist"` in app.json).

The dependencies, the build and what the app's `.gitignore` names stay in the copy. Neither runs while a file you changed in the copy yourself is not what the app holds, which remaking would lose: it names each, to copy into the app or remove. Never bring a build back by hand: it would publish without its source. Keep what the app cannot hold (raw media) in the shared home, where the next conversation finds it. Read `vfsChanges`. Publishing commits everything in the app, whatever a `.gitignore` says. Without a sandbox, write static files.

### Checking

`domain__filesystem__exec` `./check` in `/apps/<slug>` (`--viewport 390x844`, up to four; `--path /route`; `--only <file>.js`, repeatable, to run some of `checks/`, or `--failed`; `--parallel N`) opens the preview, the working tree, in a browser as the person whose turn this is. Its output lists what went wrong; `/apps/<slug>/.checks/latest/` holds the rest:

- `<W>x<H>.png` with `domain__filesystem__file_read`: what the page looks like, `<W>x<H>-after.png` where the assertions left it; `icon-512.png`, `icon-64.png` the installed icon.
- `report.json`, per viewport: `console`, `failedRequests`, `policyViolations` (a fetch to an origin missing from connect shows here), `refusedReads` (reads refused this person, which the page shows as sentences), `failedAsks` (asks refused or failed), `writes`, `askWrites`, `notifications`, `accessibility` (the page's text and structure) and `assertions`.
- A write's entry: `operation`, `path` (a move's source), `destination`, a move of many's `patterns` and `where`, a run's `args` and `exitCode`, then `mocked` or a refusal's `errorCode` and `message`; the output prints a `mocked write:` or `refused write:` line each. An ask's in `askWrites`: `status`, `text` and its `writes`.
- A failed ask's entry: `status`, `text`, `errorCode`, `message`, `hint`, and on the preview `reply` (a reply that was no JSON) or `failure` (the assistant's own words, such as a provider refusing the schema or model).

No check hears the app. Listen to a sound you made or changed before publishing it, as you look at a page: in the sandbox, run the app's own audio code (an `OfflineAudioContext` in a browser), write what it plays to one WAV, before the change and then after, and `domain__filesystem__file_read` it with `listenFor` asking how the two differ (onset, pitch, what each resembles). Of a new sound, make two or three takes and compare those. Levels and passing assertions never say what it sounds like. One not played to you (written down by another model, or not at all) you have not heard: compare onset and spectrum too, tell the person so, and give them the recordings (`domain__filesystem__file_show`).

Assertions are `checks/*.js` in the app, each the body of an async function run in the page: returning passes (the value is the message), throwing fails. Each viewport is a fresh browser, storage empty; its assertions run in order in one page, so one's state is the next's, and a reload ends the one running. Each sets the state it depends on and puts back what it changes: one leaving another mode on has every later file test that mode, and still pass.

```js
const meals = document.querySelectorAll('#meals li');
if (meals.length === 0) throw new Error('no meals listed');
return `${meals.length} meals`;
```

A check's writes are judged and answered as real (a missing action exits 127) but made nowhere, `mocked: true`, so later reads and writes see the household unchanged (no file it created): an assertion's `await apps.writes()` is this viewport's `{ writes, askWrites, notifications }` so far. Its notifications reach nobody: each viewport starts with them off, `enable` turns them on, and each `notifications` entry is an `operation` (`enable`, `disable`, `notify`), a notify's fields, then `mocked` or an `errorCode`.

All viewports share the check's 5 minutes, and each runs every assertion. While working, run the files a change touches with `--only` at one `--viewport`. `--failed` runs the files that have not passed as they are now (failed, cut by the deadline, new or edited): after a fix, and again until none is left where a suite outlasts one check. It knows nothing of what an edit to the app broke: run them all once, bare, before publishing. In a long suite only files about layout need a second viewport. `--parallel N`, up to 4, runs N files at once, each in a fresh page: for files that need nothing an earlier one left. It takes no `-after.png`, and a page that asks on load asks once per file. The output names the slowest where they took long (`took` in the report): quicken those without testing less: set the app's clock rather than wait in real time, compute once what samples share, and have a test hook compute only what is read (a position without drawing what stands there).

A check's household always answers. `./check --refuse read` (or `write`, `ask`, `notify`, `settings`; repeatable) answers every such call `transient_dependency` instead, nothing sent or counted, and runs only the files `--only` names. The page must say so in a sentence: an error it leaves uncaught is exit 1. Run it for each kind the app calls, before publishing.

Exit 1: an assertion failed or the check did not finish; past the household's limit it waits. Run it bare: piped, the sandbox's timeout applies.

A check's asks are real and counted, answering within the check's 5 minutes; its page's file writes in them and bare action runs (`./<name> <words>`) are mocked, and any other command is refused. Each viewport reloads the page, so an ask on load runs once per viewport and may outlast settling: test asks from an assertion that awaits them, with one `--viewport`.

### Publishing and after

- `./publish` commits the working tree and serves it, answering the link. It refuses an invalid manifest, a missing root, an instructions file missing, empty or over its bound, and unpinned outside code, naming each.
- An app the household shares as an **app space** is granted only the reads, origins, ask servers and write patterns (as written) an owner approved; the preview is not held to that. When the publish answer names what waits on an owner, tell the person: an owner approves it on the spaces page.
- `./history [--limit N]` lists commits newest first, the served one marked; `./rollback <rev>` (a hash or `HEAD~1`) serves an earlier one, history kept, and leaves unpublished work as it is.
- What you change in a published app is this conversation's alone until you publish; others see the served version and change files of their own. Once another has published, `./publish` refuses: `./update` brings its work into your files and names each conflict for you to settle; check again, then publish. `./history` also names conversations with unpublished work, and `./restore <name>` brings theirs here.
- `./restore [rev]` puts the working files back to the served commit, or to `<rev>`: what "go back to the published version" asks after edits. What they held is kept as a commit it names. `./diff [rev]` lists the files that differ: say that they match only once it does.
- Rename by moving `/apps/<slug>` to `/apps/<new-slug>`; old links keep working. Delete with `domain__filesystem__remove` on `/apps/<slug>`, refused while it is an app space: an owner removes the space first.
- A limit (apps, bytes, checks) is refused naming it and its value: tell the person rather than retrying.

### When it breaks

`/apps/<slug>/errors`, once a page has reported one, holds what viewers' browsers met (the library reports uncaught errors, unhandled rejections and failed reads, writes, asks, notifications and settings itself; one the app swallows never arrives), newest first, a JSON object a line: `time`, `kind` (`error`, `rejection`, `read`, `write`, `ask`, `notify`, `settings`, and `background`: the script's run failed, its `background` saying how it `ended` and of which `commit`, once a day for each way, commit and person; a syntax error has no line), `message`, `stack`, `route`, `read` (a failed read's path and envelope), `write` (its paths and envelope, never what it wrote), `ask`, `notify` and `settings` (a failed one's code, message and hint, never what was asked, said or picked), `viewer` and `origin` (`published` or `preview`). Another member's entry is `reduced` to `name` (the error type), `frames` (places in the app's files), a read's or write's mounts and code, and an ask's, notification's or settings' code: ask them, or check.
