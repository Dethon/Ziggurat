# 04: A viewer turns notifications on and the open page notifies them

**What to build:** The tracer bullet. On a published built app, a person taps the app's switch, agrees to their browser's prompt, and the page's `apps.notify` then reaches their devices, whoever built the app. The notification has the app's icon, and a tap opens the app where it points. They can see whether notifications are on and turn them off on that device. Limits come in 05 and a check's mock in 12, so nothing is deployed from this ticket alone. See the spec's "Recipient and consent", "The client library", "Who a run acts for", "Fetching" (push endpoints), "Storage and privacy" and "Deployment".

**Blocked by:** 02: One module decides who may open an app and what it reaches; 03: One dialler reaches public addresses only

**Status:** ready-for-agent

- [ ] `apps.notifications.enable()`, `.disable()` and `.status()`, and `apps.notify({ title, body, path, tag })`, are in both forms of the library. Status tells apart on, off, blocked, needing the app installed and unavailable.
- [ ] `enable()` asks the server first and acts on its answer before it asks for permission or touches the browser's push API. It asks only from the app's call, never on load.
- [ ] The new endpoints are POSTs from the origin's own pages, settled as a read, with strict bounded bodies and `no-store`, and the worker never caches them. On the preview, turning notifications on answers that they work once the app is published.
- [ ] Only the viewer who asked is notified, never the author or another member, and on every device where they turned that app on. Turning it off on one device leaves the others on.
- [ ] A subscription keeps the viewer, the endpoint and its keys, and the accounts session, beside the repository: never in the working tree, committed, served, listed or counted toward the quota, gone with the app, and kept over a restart. Writes are atomic, one at a time for each app, and cannot bring back an app being deleted.
- [ ] **Each send** renews each device's session and verifies that it names the same person and session, then judges access and reach afresh through 02's module. What cannot be verified is not sent.
- [ ] A push endpoint is judged when saved and dialled through 03's dialler when sent: https, public and no redirects. An endpoint that is private, or resolves to both public and private addresses, gets nothing.
- [ ] `path` is absolute on the app's own origin. It is judged by the server and again by the worker, so `//host`, a backslash and another origin are refused. All fields are bounded so the encrypted message fits the sender's one record.
- [ ] In full Chromium, a push delivered through DevTools shows the app's icon and words, and a newer one with the same tag replaces it. The worker's tap handler focuses and moves an open window, or opens one. A removed app's worker shows nothing.
- [ ] **A check's session subscribes nothing and sends nothing**: until 12, both are refused, and a test shows nothing was stored or sent.
- [ ] Without push keys, status answers unavailable and nobody is asked for permission. Compose gives the apps server the existing keys, and the deployment conformance tests hold that.
- [ ] Notification text and endpoints never reach logs, metrics or the errors file, including when a call fails.
- [ ] The apps skill teaches the new calls, that the permission needs a tap and that iOS needs the app installed. The skill tests and snapshot pass, and the budget's new figure is explained beside it. The apps rules state the contracts.
