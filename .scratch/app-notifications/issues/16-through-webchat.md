# 16: An app's notifications go through WebChat

**What to build:** Somebody turns an app's notifications on with the app's own button, and from then on it
notifies them on the devices where they have WebChat's notifications, shown by WebChat. A tap opens the app
at the place the notification is about. An app never handles a push address or key.

**Why (found by the code review, 2026-11-30):** An app's page gave the server the address and keys its
notifications were sent to, and nothing showed that they belonged to its viewer's browser. Its code could
give the author's own on load, with no tap or prompt. The background script would then run as that viewer,
and what it read could be pushed to somebody else. A list of allowed push services does not stop this, as an
author can use a subscription of their own.

**Decided by the user (2026-11-30):**

- The same notification system as WebChat, a tap leading into the app.
- A button in the app is enough: no confirmation on the main site. Its code could turn its notifications on
  without a tap. That can reach only the viewer's own devices, though it can send ones nobody wanted and
  run its script as the viewer.
- 300 notifications a day from an app to a person, page and script together, rather than 50.

This replaces, for the whole feature, what tickets 03 to 06 and the spec said of push subscriptions on an
app's origin: a switch, owner and limit for each device, the browser's permission as the consent, and the
app's own icon on a notification.

**Blocked by:** 13: A check runs the background script

**Blocks:** 14's second stack test, and 15

**Status:** ready-for-agent

- [ ] Turning on, off and asking how things stand take no address, key or device. One sent with any is refused
- [ ] Turning it on is kept for the person and the app. With WebChat's notifications on nowhere it keeps
      nothing and says so, with a link that opens WebChat
- [ ] A notification reaches only its person's own devices in WebChat's store, whichever space they were
      added from, each while the session it was added from lives. A device with no session recorded is not told
- [ ] The choice ends when they turn it off, lose the app or it is deleted, and what its script saved for them goes with
      it. Nothing else ends it: no devices, a signed-out device, an outage or an unreadable store
- [ ] A device is removed from WebChat's store only by WebChat's own rules (its session has ended, or its push service
      says 410), only for the person judged, and never because of an app
- [ ] The choice and the devices are read again after a send is judged, so one turned off, removed or taken
      over meanwhile is not told
- [ ] What is shown starts with the app's name, so no app passes for WebChat. Its tag is the app's own, so it
      replaces no other app's or conversation's notification
- [ ] WebChat's worker shows it even while WebChat is on screen, and a tap opens the app without moving the
      WebChat window. A worker from before still shows it
- [ ] An app's origin asks for no permission and makes no subscription, and its worker handles no push
- [ ] The session cookie is `SameSite=Lax`, held by a test. With the apps domain elsewhere, that keeps app code from
      calling WebChat's hub as its viewer
- [ ] A check, the page library, the skill, the rules and the spec say the same, with 300 a day
- [ ] What the old design needed is deleted: the devices file, its limit, `prepare`, and the worker's push handlers
