# 05: Notifications are limited and stop when they should

**What to build:** A broken app cannot flood anyone. Notifications end when the person signs out, gives a browser to somebody else or loses the app. They pause while the household is suspended, while its `apps` feature is off, or while something cannot be checked. An outage never turns them off. See the spec's "Who a run acts for", "Limits" and "Storage and privacy".

**Blocked by:** 04: A viewer turns notifications on and the open page notifies them

**Status:** done

- [x] Sends are limited for each app session a minute, and for each app and viewer a day. The daily count survives a restart and turning notifications off and on. A refusal names the limit. Devices for each app and viewer are bounded. All are tunables in the apps server's settings alone.
- [x] A notification counts once the server accepts it. The call fails if no device took it.
- [x] A device whose session ended, or whose renewal names another person or session, is removed, and the person's other devices still hear. One the push service says is gone is removed.
- [x] A suspended household, or an accounts service that cannot be asked, sends nothing and removes nothing. Sending works again afterwards without turning anything on.
- [x] An endpoint belongs to whoever last turned notifications on there and leaves its earlier owner. Nobody can list or remove another person's.
- [x] A confirmed closed app (no longer shared, or another household's) removes the viewer's subscriptions. Spaces that are unreadable send nothing and remove nothing, for a member and for the author. A refused read does the same for the author, for whom it closes nothing.
- [x] The accounts service gains a narrow view of the household's `apps` switch. The apps server alone may read it, on the viewer's assertion, and another caller is refused. It is kept and refreshed on a save as the spaces view is. Off or unreadable sends nothing and removes nothing, and open pages are unchanged.
- [x] Session, access and the feature are judged after a send is asked for and before it leaves, so one that ends in between sends nothing.
- [x] The skill states the limits, held to the shipped settings. The apps, accounts and household configuration rules are updated.

## Comments

**Done (2026-11-30).** What later tickets build on:

- **`AppStandings.OfAsync(app, person, sessionId, ct)`** is the one judgment with no page open: session, then
  access with a `Settled` approval, then the feature. 06's runs use it, and go on only on `Stands`, which carries
  the fresh proof and the app as that person is granted it. `SessionOver` and `AccessOver` may remove what was
  kept. `NotNow` never may.
- **`AppOpening.Closed` says whether it has `Ended`.** A page answers the same 404 either way. A removed app, one no
  longer shared and another household's have ended. A refused spaces read has not, and neither has an app that
  serves nothing just now. Without this a **server rollback would have turned everyone's notifications off**,
  since an older server cannot read a manifest naming `background`.
- The accounts view is `apps-feature` (`AppsFeature(On)`), which only the apps server may read. Any save of the
  household's configuration drops what its readers kept. Open pages do not ask it.
- `AppNotifier.SendAsync` answers a `NotificationOutcome` (`Told`, `NoDevice`, `NotNow` or `Capped`), and the limit
  for each person a day is inside it, so a script's notifications count in it too. The limit for each session a
  minute is the page's alone. `NotificationDevices.ForgetAsync` removes exactly the devices that were judged, so
  one turned on again meanwhile stays. 07 deletes a person's state and next run once they have none left.
- The shipped limits are 10 a minute for a session, 50 a day for a person and an app, and 10 devices for a person and an
  app. One that reached nobody's push service still counts. `RollingDay` is shared with the ask counts, whose file
  is unchanged.
- **A device stays on the session it was turned on from.** Signing in again on it does not move it: once the old
  session ends, the person turns notifications on again there. This keeps "signing out ends them" true.
- **24 rules were each broken on purpose, and all were caught**, after three missed ones led to better tests: a
  refused or timed-out feature read that escaped as a 500, and two sends taking the last of a day together.
