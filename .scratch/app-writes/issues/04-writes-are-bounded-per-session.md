# 04: Writes are bounded per session

**What to build:** A looping or broken page cannot flood the household. The apps server counts each app session's writes and refuses past `Writes:PerSessionPerMinute` (appsettings alone, a default such as 30). A check's session counts the same way. See spec "The wire".

**Blocked by:** 01

**Status:** done

- [x] Past the limit, `POST /_vfs/<write>` is 429 `quota_exceeded`, naming the limit and its value, before anything is forwarded.
- [x] Reads are not counted.
- [x] The setting is in the apps server's `appsettings.json` and nowhere else.

## Comments

**Done (2026-11-28).** What 05-10 build on:

- **Where it counts**: `AppPages.ReadAsync`, after the viewer and app are settled (so nobody and a stranger
  still get the one 404 and spend nothing) and the operation is known to be in `AppReads.Operations.Writes`,
  **before the body is read** and before anything is forwarded — as `/_errors` counts before parsing, so a
  malformed write still spends the minute (a loop is a loop). Reads never touch the count.
- **The limiter is extracted**: `McpServerApps/Serving/SessionMinutes.cs` (`SessionMinutes(clock, limit)`,
  `Admitted(session)`, `Limit`), the fixed minute per session `AppErrorReports` had inline; each kind keeps
  its own instance, so a page's error reports and its writes never spend each other's minute. Keyed on the
  `__Host-app-session` cookie, as the error count is.
- **The setting**: `AppsSettings.Writes` (`AppWriteSettings.PerSessionPerMinute`, default 30), in
  `McpServerApps/appsettings.json` alone (not compose, not `.env`).
- **The refusal**: `AppReads.WritesCapped(limit)` in `Domain/Apps/AppReads.cs`, 429 `quota_exceeded`,
  "This page has reached its limit of {limit} writes a minute, so nothing was written.", hint to show the
  app is writing too often. `no-store` as every `/_vfs` answer. 10's skill should state the limit and the
  code; `AppsSkillTests` can hold the number to `new AppWriteSettings().PerSessionPerMinute` (or the
  shipped file's value).
- **A check's session counts**, unlike `/_errors` (where a check's report is answered 204 before
  counting). For 07: a check's 429 write is today **a failed request** in the check's report (it is no
  422), not a `refusedReads` entry; 07 decides whether it becomes a `writes` entry with code
  `quota_exceeded` (the spec's "refused write" line reads naturally for it).
- **For 09**: a 429 write rejects in the library as `ReadError` with `errorCode` `quota_exceeded`, so it
  will be reported as a `write` error like any other refusal (spending the error minute, which is separate).
- Tests: `AppsWritesTests.ASessionPastItsWritesAMinute_IsAnswered429_AndNothingIsForwarded` (limit 2 on a
  `FakeTimeProvider`: reads interleaved and past the limit still answered, a create past it refused too,
  another session and the next minute admitted, nothing past it reaches the mount),
  `AppsWritesTests.AChecksSession_CountsItsWritesToo`; `AppsRuntimeErrorsTests` unchanged and green on the
  extracted limiter.
- Review pass B: `AppReads.WritesCapped` is `AppCalls.WritesCapped`; the 64 KiB body bound is the wire's
  `AppCalls.MaxArgumentBytes` (was `AppPages.MaxArgumentBytes`).

**Smoke pass 23 fixes (2026-11-29), D1 (user: per viewport).** A check's `Writes:PerSessionPerMinute` was one budget
for all its viewports, so a page writing 16 times a load passed at 390x844 and drew `refused write: quota_exceeded`
at 1280x800. A check's write is now counted under the viewport it arrived in (`CheckWrites.Arrival.Viewport`, the
ordinal `CheckWrites.Begin` gives each viewport; the key is the session cookie and that ordinal), so the same page
behaves the same at every size; outside a check a session's budget is unchanged (keyed on the cookie alone), and a
write past it within one viewport is still refused. Test: `AppChecksTests.AChecksWritesAMinute_AreCountedPerViewport`
(limit 1, one write per load, two viewports: both mocked), red first.

**Smoke pass 23 fixes (2026-11-29), D5.** The per-minute refusal said `retryable: false` while its hint said the app
may write again within the minute. Retryability is the code's (`tool-errors.md`): `quota_exceeded` is a period's
limit that asking again soon changes nothing for (the asks' daily cap keeps it), so `AppCalls.WritesCapped` is now
429 **`rate_limited`** (retryable, the taxonomy's "wait, then make fewer calls"), hint unchanged. The wire code a page
or a check sees changed (`refused write: rate_limited: …`); the skill says `rate_limited`. Tests:
`AppsWritesTests.ASessionPastItsWritesAMinute_IsAnswered429_AndNothingIsForwarded` (code and `retryable: true`),
`AChecksSession_CountsItsWritesToo`, `AppChecksTests.ARefusedWrite_…`, red first.
