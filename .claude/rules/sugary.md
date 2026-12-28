---
paths:
  - "McpServerSugary/**"
  - "Sugary.Client/src/**"
  - "Domain/Tools/Sugary/**"
  - "Domain/Contracts/ISugaryLog.cs"
  - "Tests/Integration/McpServerTests/*Sugary*"
  - "Tests/Unit/Domain/Sugary/**"
---

# Sugary, per person

## Server

- **`SugaryDbContext`'s query filters on `Owner` are the only owner check**: no route or mount read carries its own predicate. `IgnoreQueryFilters()` only in work that wakes for no request or precedes knowing anyone, spelling the owner out in every query.
- `legacy` rows are nobody's; the `People` migration spells the value out and must never follow the constant.
- The server believes only `X-Ziggurat-Assertion` (channel `sugary`). Direct calls (`localhost:6017`, `npm run dev`) need headers from `localhost:5004/accounts/verify?channel=sugary` with a `mint-session` cookie.
- **A stale save merges per field** (user's decision, 2026-11-05), a two-sided contract: the app sends `loaded` and returns untouched fields exactly as recorded (`edit.ts`), or they read as her change; the server lays changed fields over the record as it is now (`StaleEdits`); both changed differently is 409 with that record as `current`, which the app shows, dropping what she typed (user's decision, 2026-12-26).
- **The app names a new record** (`?id=`, one per sheet or meal): sent again after a lost answer it is saved as it now says, never a second (`SentAgain`).
- A refusal's `code` is worded by the app in her language (`errors.ts`), never the agent's English.
- **The mount answers for the call's `_meta` principal**; a call naming nobody is `permission_denied`, never an empty log: a false fact about a health record. Whatever could not be read is said, never shown as nothing logged.
- Every model call runs on the agent's own model, and a barcode-less food's estimate is answered, never kept (user's decisions, 2026-12-04).
- Kept in step with the app's twins: `CycleForecast`, `CycleCounting` and `RefusalCode` through `Sugary.Client/src/cases/*.json`; `GlucoseStatistics` with the README's `GlucoseQueries`.

## Who has it

- **On for a person once an owner says so** (`usesSugary`; user's decision, 2026-11-19), read as **on** when the view omits it. Off: the app and their mount log are refused, and nobody sees them under `people/`.
- **Nothing runs for a disabled member or a suspended household**: not polled, not watched, not reminded, and a watch they wrote over somebody else stops too. Sugary merely off for a watch's writer does not stop it: a parent who keeps no log may watch a child's.
- **Everyone's log is for a reader an owner granted it** (`readsSugaryLogs`; user's decision, 2026-11-12), never a role; the owner is never parsed from a path. The app shows it read only (2026-11-19): `?person=` on GET/HEAD alone.

## Glucose

- The LibreLinkUp password is sealed and **no route answers it**. A Sugary-off household is still polled (user's decision, 2026-11-18); only its watches go quiet.
- **Watches** judge her own raw readings, never imports. Unreadable features count as **on** (a medical alarm must not go silent). A trigger with no state row is judged without firing; one that cannot be judged gets no row, which would fake a crossing. **A fire that reached nobody leaves its episode unfired.** A watch's hours are its household's, proved by its delegation; accounts away, the last zone it named, never no alarm (user's decision, 2026-12-27).
- Readings are mg/dL everywhere; mmol/L is ÷ 18.016 to one decimal in both app and mount.
- **Smoothing** (user's decision, 2026-11-23): `GlucoseSmoothing` moves a reading at most 4 mg/dL, so a real low still reads under 70. **Stored readings, `/current` and watches stay raw.**
- **Blood readings** stay apart from the sensor's everywhere, typed in her unit, never guessed or prefilled (user's decisions, 2026-12-02).
- **Chart marks** (user's decisions, 2026-11-30): the curve alone is drawn exactly as before, no second axis, and nothing is ever worked out from carbs, units and glucose together. **No profile or pen value is a number to dose from.**
- `import-glucose` reads its token from `--token-file`, never printed.

## The widget (user's decision, 2026-11-23)

`/widget/<token>/…` is the one route past the session check, read only. **The address is a credential**: the `sugary.*` host must never gain an access log. KWGT re-fetches a changed image address but never re-runs a `wg()` text, so the image shows a clock time, never an age.

## The client

- The service worker passes `/accounts/*` to the network, or sign-in loops.
- **Desktop is one media query**: below it the wrappers are `display: contents`, so the phone DOM and layout stay as they were, byte-identical in screenshots. The tabs stay one `<nav aria-label="Sugary">`.
- A phone hears only while its subscribing session lives; the period reminder is opt-in (lock screens).
