# 04: A viewer turns notifications on and the open page notifies them

**What to build:** The tracer bullet. On a published built app, a person taps the app's switch, agrees to their browser's prompt, and the page's `apps.notify` then reaches their devices, whoever built the app. The notification has the app's icon, and a tap opens the app where it points. They can see whether notifications are on and turn them off on that device. Limits come in 05 and a check's mock in 12, so nothing is deployed from this ticket alone. See the spec's "Recipient and consent", "The client library", "Who a run acts for", "Fetching" (push endpoints), "Storage and privacy" and "Deployment".

**Blocked by:** 02: One module decides who may open an app and what it reaches; 03: One dialler reaches public addresses only

**Status:** done

- [x] `apps.notifications.enable()`, `.disable()` and `.status()`, and `apps.notify({ title, body, path, tag })`, are in both forms of the library. Status tells apart on, off, blocked, needing the app installed and unavailable.
- [x] `enable()` asks the server first and acts on its answer before it asks for permission or touches the browser's push API. It asks only from the app's call, never on load.
- [x] The new endpoints are POSTs from the origin's own pages, settled as a read, with strict bounded bodies and `no-store`, and the worker never caches them. On the preview, turning notifications on answers that they work once the app is published.
- [x] Only the viewer who asked is notified, never the author or another member, and on every device where they turned that app on. Turning it off on one device leaves the others on.
- [x] A subscription keeps the viewer, the endpoint and its keys, and the accounts session, beside the repository: never in the working tree, committed, served, listed or counted toward the quota, gone with the app, and kept over a restart. Writes are atomic, one at a time for each app, and cannot bring back an app being deleted.
- [x] **Each send** renews each device's session and verifies that it names the same person and session, then judges access and reach afresh through 02's module. What cannot be verified is not sent.
- [x] A push endpoint is judged when saved and dialled through 03's dialler when sent: https, public and no redirects. An endpoint that is private, or resolves to both public and private addresses, gets nothing.
- [x] `path` is absolute on the app's own origin. It is judged by the server and again by the worker, so `//host`, a backslash and another origin are refused. All fields are bounded so the encrypted message fits the sender's one record.
- [x] In full Chromium, a push delivered through DevTools shows the app's icon and words, and a newer one with the same tag replaces it. The worker's tap handler focuses and moves an open window, or opens one. A removed app's worker shows nothing.
- [x] **A check's session subscribes nothing and sends nothing**: until 12, both are refused, and a test shows nothing was stored or sent.
- [x] Without push keys, status answers unavailable and nobody is asked for permission. Compose gives the apps server the existing keys, and the deployment conformance tests hold that.
- [x] Notification text and endpoints never reach logs, metrics or the errors file, including when a call fails.
- [x] The apps skill teaches the new calls, that the permission needs a tap and that iOS needs the app installed. The skill tests and snapshot pass, and the budget's new figure is explained beside it. The apps rules state the contracts.

## Comments

**Done (2026-11-30).** What later tickets build on:

- **Wire**: `AppNotifications` (`status`, `prepare`, `enable`, `disable`, `notify`) and `AppNotification`, whose
  `Problems()` judges one and whose `Payload()` is what the worker is sent. 12 replaces the two refusals at the
  top of `NotificationRequests.AnswerAsync`; the check's is first, so nothing of a check's request is judged.
- **`AppNotifier.SendAsync(app, person, notification)`** is what a script's notification will use too (06). It
  needs no page. It answers how many devices took it, null for none to tell. It asks for a `Settled` approval, and
  each session is asked about once a send.
- **`SessionRenewals`** is now the one check that a session still stands, taken out of `AppViewers`, which uses it.
  It tells apart `Ended`, `Suspended`, `SomebodyElses` and `Unchecked`. 05 removes a device on `Ended` and
  `SomebodyElses`, and on a push service's 404 or 410. Here they are only not told, and the devices stay.
- `NotificationDevices` keeps `<app>/devices`. A re-sign-in on a device leaves it on its old session until
  notifications are turned on there again: 05 decides whether opening the app should move it to the new one.
- Refusals are 422 (`unsupported_operation` on the preview or without keys, `not_found` with no device on,
  `permission_denied` from a check), 400 `invalid_argument`, and 503 `transient_dependency`. The library throws
  `apps.NotificationError`, reported as the new errors kind `notify`.
- `PublicDialler.JudgeAsync` judges a host without dialling it. A kept connection is now let go after 2 minutes,
  so a judgment does not last longer.
- **Security checks were each broken on purpose** (16 changes, such as skipping the renewal, dialling unjudged or
  logging the exception). Each was caught by the test written for it.

Not shown by any test, and left for 15: a real push service, a real tap, the prompt on an iPhone (it is asked for
after one request to the server, and Safari may want it sooner), and **whether Android draws an SVG notification
icon**. The app's icon is SVG only, and the tests see its address, not its drawing. Deleting an app while a device is
being saved is handled as the ask counts' file is, and is not raced in a test.
