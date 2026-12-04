---
paths:
  - "McpServerSugary/**"
  - "Sugary.Client/**"
  - "Domain/Tools/Sugary/**"
  - "Domain/Contracts/ISugaryLog.cs"
  - "Tests/Integration/Fixtures/SugaryServer.cs"
  - "Tests/Integration/McpServerTests/*Sugary*"
  - "Tests/Unit/Domain/Sugary/**"
---

# Sugary, per person

## Who owns a row

- **`SugaryDbContext`'s query filters on `Owner` are the only owner check**: no route or mount read carries its own predicate. Routes get it bound, never from the container. `IgnoreQueryFilters()` only in work that wakes for no request or precedes knowing anyone (reminders, poller, imports, watch engine, widget token lookup), each spelling the owner out in every query.
- Who is shown a (household-owned) glucose watch is `SqliteGlucoseWatches.ListAsync`, not a filter.
- **`legacy` rows are nobody's** (pre-person and `import` rows); the `People` migration spells the value out and must never follow the constant. The household migration gives them to `--sugary`'s person.

## The API

- **The server believes only `X-Ziggurat-Assertion`** (channel `sugary`), never the other forwarded headers; no person (the guest included) is 401 before any route binds. Direct calls (`localhost:6017`, `npm run dev`) need headers from `localhost:5004/accounts/verify?channel=sugary` with a `mint-session` cookie.
- A person's log writes run one at a time; a model call never holds that turn.
- **A stale save merges per field** (user's decision, 2026-11-05), a two-sided contract: the app sends `loaded` and returns untouched fields exactly as recorded (`overRecord`: minute times, trimmed notes, rounded mmol/L), or they read as her change; the server lays changed fields over the record as it is now (`StaleEdits`); both changed differently is 409.
- A refusal's `code` is worded by the app in her language (`errors.ts`), never the agent's English.

## Glucose

- The LibreLinkUp password is sealed (AES-GCM, key from `.env` `SUGARY_SEALING_KEY`, associated data household + person) and **no route answers it**; without the key only linking is off.
- The poller writes only where `LinkedAt`/`PatientId` are unchanged since read; an unopenable password is recorded as failing. **A Sugary-off household is still polled** (user's decision, 2026-11-18); only its watches go quiet. `FailureDetail` is shown, so never a reason.
- **Watches** judge her own readings only, never imports. Sugary off (household or person, the `sugary-off` view): nothing judged, state rows deleted, so nothing fires late; unreadable features count as **on** (a medical alarm must not go silent). A trigger fires on entering; with no state row it is judged without firing; one that cannot be judged gets no "not holding" row (it would fake a crossing).
- **A fire that reached nobody leaves its episode unfired**; `LastFiredAt`/`Spent` come only from a reached fire, in one transaction guarded on what was read.
- A watch's prompt runs as its last writer on the agent's delegation; `userId` is a label the agent does not believe.
- Glucose watches and the home's `home-watches` divide by subject (a person's sensor vs the home's entities).
- `import-glucose` rows are the named person's, never `legacy`; the token is read from `--token-file`, never printed (`--token` refused).
- Readings are mg/dL everywhere; mmol/L is ÷ 18.016 to one decimal in both app and mount. **`GlucoseStatistics` and the README's `GlucoseQueries` weight time the same way** (`GlucoseStatisticsParityTests`); `lowest`/`highest` are single readings, never a bucket mean.
- **Chart marks** (user's decisions, 2026-11-30): the curve alone is drawn exactly as before; marks sit behind the line, no second axis, and nothing is ever worked out from carbs, units and glucose together. A log that could not be read is said, never drawn as nothing logged.
- **Blood readings** (user's decisions, 2026-12-02) stay apart from the sensor: readings, statistics, smoothing, `/current`, watches and the widget never read them. Typed in her unit, never guessed or prefilled.
- **Smoothing** (user's decision, 2026-11-23): `GlucoseSmoothing` moves a reading at most 4 mg/dL from the median, so a low of 65 or less still reads under 70; `Reach` stays under five minutes, since a real low can be one point. **Stored readings, `/current` and watches stay raw.**

## The widget (user's decision, 2026-11-23)

- `/widget/<token>/…` is the one route past the session check, read only. **The address is a credential**: the `sugary.*` host must never gain an access log (`DeploymentConformanceTests`). Access is decided on the log the token row names, never the address.
- KWGT (measured on a phone) re-fetches a changed image address but never re-runs a `wg()` text: nothing acted on may depend on one, and the image shows a clock time, never an age.

## People, the mount and reminders

- Every model call runs on the agent's own model (user's decision, 2026-12-04). A barcode-less food's estimate (user's decision, 2026-12-04) is answered, never kept: she checks and saves it on the sheet.
- The README and skill say **no profile or pen value is a number to dose from**. The Cycle tab is hidden only from a man who said so.
- **Sugary is on for a person once an owner says so** (`usesSugary`, user's decision, 2026-11-19): off for somebody new, on for everyone present when it shipped (the migration's column default; the store writes it on every new person). Read **on** when the view omits it. Off: the app and their own mount log are refused, and nobody sees them under `people/`.
- **Everyone's log, for a reader an owner granted it** (`readsSugaryLogs`, user's decision, 2026-11-12; owner-granted, never a role). The owner's `Account` is the reader's tenant plus the view's user id, **never parsed from a path**. Without the grant `people/` is `permission_denied`, never empty. The view is cached a minute.
- **The app shows a reader everyone's log, read only** (user's decisions, 2026-11-19): `?person=` on GET/HEAD alone (anything else 403); the pantry is the household's and ignores `person`. Anything that writes, estimates, links or subscribes stays `Person.Account`.
- **The mount answers for the call's `_meta` principal**; a call naming nobody is `permission_denied`, never an empty log (a false fact about a health record). `glucose` is left out of a query only when the statement names other tables alone; left out is absent, never empty.
- A phone hears only while its subscribing session lives (unverifiable: told nothing); a reminder no phone took is not spent. The period reminder is opt-in (lock screens). `CycleForecast` and `CycleCounting` are pinned with the app's twins to `Sugary.Client/src/cases/*.json`: change both.
- The mount's description names no zone (it is served before any call).

## The client

- A 403 with `X-Ziggurat-Refusal: suspended` goes to the account page; the service worker must pass `/accounts/*` to the network, or sign-in loops.
- **Desktop is one media query**: below it the wrappers are `display: contents`, so the phone DOM and layout stay as they were; a wrapper only groups DOM-adjacent sections. The tabs stay one `<nav aria-label="Sugary">` (E2E finds them by it).
- The person picker renders only when somebody besides the signer is offered (phone screenshots stay byte-identical); a pick survives a reload, never the next open or another signer. Pantry addresses never carry `person`.
