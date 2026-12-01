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

**Status:** done

- [x] Turning on, off and asking how things stand take no address, key or device. One sent with any is refused
- [x] Turning it on is kept for the person and the app. With WebChat's notifications on nowhere it keeps
      nothing and says so, with a link that opens WebChat
- [x] A notification reaches only its person's own devices in WebChat's store, whichever space they were
      added from, each while the session it was added from lives. A device with no session recorded is not told
- [x] The choice ends when they turn it off, lose the app or it is deleted, and what its script saved for them goes with
      it. Nothing else ends it: no devices, a signed-out device, an outage or an unreadable store
- [x] A device is removed from WebChat's store only by WebChat's own rules (its session has ended, or its push service
      says 410), only for the person judged, and never because of an app
- [x] The choice and the devices are read again after a send is judged, so one turned off, removed or taken
      over meanwhile is not told
- [x] What is shown starts with the server's own label and then the app's name, so no app passes for WebChat. Its tag is the app's own, so it
      replaces no other app's or conversation's notification
- [x] WebChat's worker shows it even while WebChat is on screen, and a tap opens the app without moving the
      WebChat window. A worker from before still shows it
- [x] An app's origin asks for no permission and makes no subscription, and its worker handles no push
- [x] The session cookie is `SameSite=Lax`, held by a test. With the apps domain elsewhere, that keeps app code from
      calling WebChat's hub as its viewer
- [x] A check, the page library, the skill, the rules and the spec say the same, with 300 a day
- [x] What the old design needed is deleted: the devices file, its limit, `prepare`, and the worker's push handlers

## Comments

**Built on 2026-11-30** (`9112c6d56`, with the review's other fixes in `b09999372` and `b240118ba`).

- **The hole was real.** A test that turned an app on as one person, with another's endpoint and keys, got `{"on":true}`
  from the code as it was. It is now refused: `enable` takes nothing at all.
- **Could app code add the author's device to WebChat as its viewer, and so get around this? No.** In Chromium, on the
  running smoke stack:

  | Page | The session cookie | The chat hub |
  |---|---|---|
  | WebChat's own (the control) | sent | let in: the socket opened (101) and both negotiates answered 200 |
  | A real app page, as served | no request left the page | never reached: all three attempts were blocked |
  | The same page with its content policy switched off | not sent (the two negotiates: `SchemefulSameSiteLax`) | socket refused, both negotiates 401 |

  Only Chromium was tried. The hub checks no `Origin`, so the cookie's `SameSite=Lax`
  (`TheSessionCookie_IsHttpOnlySecureAndLax`) and the apps domain being outside the cookie's
  (`DeploymentConformanceTests`) are what hold. The first attempt at this proved nothing: a page made up by the test
  tool failed to reach anything, whatever its cookies.
- **Two things are kept apart**: `NotificationChoices` (who turned an app on) and `WebChatDevices` (where they are told).
  Losing every device ends neither the choice nor what the script saved. Before, losing the last one ended both.
- **Both are read again after a send is judged**, since judging asks the accounts service about each session. A device
  taken over by somebody else in that time used to be told (found by the review).
- **A device goes only by WebChat's own rules.** A push service's 404 used to remove one and no longer does, as in
  WebChat.
- **The app's name is put first in the title.** At the end, as a space's name is, it would be the first thing cut.
  Since the second review (below), only the server's own label comes before it.
- **The notification shows WebChat's icon, not the app's.** Whether a service worker on WebChat's site could load the
  app's icon was not tried, since the app serves it only to a signed-in viewer.
- **The worker from before this change**, run with an app's notification: it shows it, with the app's name. A tap moves
  the open WebChat window to the app, then fails to focus it, which does no harm.
- **The skill's body stays at 4,640 tokens** (measured 4,640): what it teaches is simpler, and it still says that a tap
  is the only consent.
- **Every rule was broken on purpose, 32 in all; 29 were caught at first.**
  - Two were missed because no test held them, and now one does: until somebody turns an app on, none of their sessions is
    asked about and none of their devices removed; and turning it off stops a run still waiting for the runner.
  - The third break changed nothing, and the test meant to catch it passed for another reason. A new break and a test
    on the real runner now catch it. Looking into it found a fault from before this branch: a model's reply to a
    schema with half a character in it, or nested too deep, made an app's ask fail on the server. It is now an invalid
    reply (`b240118ba`).
- **The launcher changed, so ticket 01's rounds were run again, on an image whose two files match the commit: 6,060
  rounds, no failures.** Every greedy script was ended for memory, every script after one ran correctly, and no
  container restarted during its rounds. Another session kept all 32 cores busy for much of the typed array rounds (23:18 to about 23:30).

  | What exhausts memory | Rounds | Ended for memory | Next script failed | Container restarts |
  |---|---|---|---|---|
  | Workers that each hold 4 MB | 1,000 | 1,000 | 0 | 0 |
  | Workers started without end | 1,000 | 1,000 | 0 | 0 |
  | WASM memory | 1,000 | 1,000 | 0 | 0 |
  | The JavaScript heap | 60 | 60 | 0 | 0 |
  | Typed arrays | 3,000 | 3,000 | 0 | 0 |

- **In real Chromium, with WebChat's own worker** (`WebChatPushE2ETests`): an app's notification is shown on WebChat's
  own page, under the app's name, beside a conversation's. The worker's own click handler, run in the page with a
  stand-in for the tap, opens a window for the app. The second stack pass, on the real containers, is in 14.
- **Left for 15**: a real push service, a real tap (and whether it opens the installed app), Android's and an
  iPhone's behaviour, and any browser but Chromium.

**After a second review (`0fb48f91e`, 2026-12-01)**, which looked for ways to break this:

- **Nothing reached another person's device or led outside the app's own address.** Other recipients, devices added as
  the viewer, replaced notifications, links, races, outages and households were all tried on the code, and held.
- **An app's name is not enough to tell it from WebChat.** I had counted that criterion as met, and it was not. Names
  are their author's, need not be unique, and are not approved. "Approval needed: Approve exec?" from an app of that
  name looked much like WebChat's own, under WebChat's icon. A notification now starts with the server's own
  "App", then the name with nothing hidden in it. **The label shows that it comes from an app, not which one**:
  another app may have the same name.
- **A script that ended before a call was answered counted as done**, with its state kept, so an alert could be lost for
  good. An unawaited `main();` did it. That run now fails, names the calls and keeps nothing. 11 and 13's "done" is
  that much stricter, so a script that did this without harm now fails too, in `./check` as well.
- **A device is removed in one step, and only as it was judged.** It used to go by its address, so one added again on a
  newer session while a send was judged could be removed for the old one.
- **Halves of characters as the keys of one object** became one key twice, which ended the run. They now cut that
  call alone.
- **Left as they are**: a late error that the script's own listener prevents still fails the run, since the bootstrap
  hears it first (the run keeps its old state). WebChat's own removal of a device still goes by its address alone, as it
  did before this branch. A user moved to another household would have their devices removed by apps they had turned
  on in the old one, but nothing can move a user.
- **Each of these rules was broken on purpose, 16 in all; 14 were caught at first.** The two missed were the conditions
  in the removal's transaction: every test changed the device before the first look at it. Two new tests hold them
  every time, one by saving the device again through the real connection just before the transaction is made.
- **`bootstrap.mjs` changed again, so ticket 01's rounds ran a third time**, on an image whose two files match the commit:
  **6,060 rounds, no failures** and no container restarts during them (1,000 each of workers that hold 4 MB, workers
  started without end and WASM memory; 60 of the JavaScript heap; 3,000 of typed arrays). Another session kept all 32
  cores busy for the last 11 minutes of the typed array rounds (02:33:56 to 02:45:00).
