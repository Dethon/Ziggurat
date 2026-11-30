# 12: A check shows what a page would have sent

**What to build:** When the agent checks an app that notifies, the page acts as though notifications were turned on and sent, and the check report lists them. Nobody is subscribed or notified. This replaces 04's interim refusal. See the spec's "Checks".

**Blocked by:** 04: A viewer turns notifications on and the open page notifies them

**Status:** done

- [x] In a check, turning notifications on or off and `apps.notify` are judged as real calls are. A refusal is the same envelope, and anything else is answered as mocked.
- [x] The mock applies only because the check's own call token was verified. Nothing a page sends can turn it on or off.
- [x] The library takes that answer before it asks for permission or touches the push API. In the checks' browser, with no push service to reach, the switch works, and nothing is reported as a failed request.
- [x] Within a viewport, status follows what the page did. Each viewport starts with notifications off.
- [x] The report lists each mocked or refused notification by viewport, from the server's own record, so one sent around the library is listed too. The summary has a line for each, and none changes the exit code.
- [x] An assertion can read the mocked notifications as it reads the check's writes, once those the page has sent are answered.
- [x] Tests show that nothing was stored or sent and that no real limit was used. The page limit applies to each viewport, as for writes.
- [x] The skill teaches the report and what an assertion reads. The skill tests and snapshot pass, and the apps rules are updated.

## Comments

**Done (2026-11-30).** What 13 builds on:

- `NotificationRequests.MockedAsync` answers a check's page. It is chosen by `ViewerProof.CheckCall` alone, and it
  reaches no device, count, session or network. An `enable` in a check is judged by its shape, and **its push
  service is never resolved**, so a private address is refused only outside a check.
- What a page does about notifications is kept on `CheckWrites` as an `AppNotificationEntry`, before it is
  answered, as a write is. The report's `notifications` and `apps.writes()`'s come from that one record. 13 lists a
  script's under its own run, since a script belongs to no viewport.
- **The library now asks the server before the browser in all three calls.** `status()` asks once with no
  endpoint, then again with one if this browser has a subscription. `enable()` goes no further than `prepare` in a
  check, so it is listed as `enable`.
- Each viewport starts with notifications off, and its page's minute is counted for it alone. Nobody's day is used.
- 15 rules were each broken on purpose, and all were caught.
