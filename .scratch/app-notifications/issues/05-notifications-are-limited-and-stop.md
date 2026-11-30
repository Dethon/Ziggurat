# 05: Notifications are limited and stop when they should

**What to build:** A broken app cannot flood anyone. Notifications end when the person signs out, gives a browser to somebody else or loses the app. They pause while the household is suspended, while its `apps` feature is off, or while something cannot be checked. An outage never turns them off. See the spec's "Who a run acts for", "Limits" and "Storage and privacy".

**Blocked by:** 04: A viewer turns notifications on and the open page notifies them

**Status:** ready-for-agent

- [ ] Sends are limited for each app session a minute, and for each app and viewer a day. The daily count survives a restart and turning notifications off and on. A refusal names the limit. Devices for each app and viewer are bounded. All are tunables in the apps server's settings alone.
- [ ] A notification counts once the server accepts it. The call fails if no device took it.
- [ ] A device whose session ended, or whose renewal names another person or session, is removed, and the person's other devices still hear. One the push service says is gone is removed.
- [ ] A suspended household, or an accounts service that cannot be asked, sends nothing and removes nothing. Sending works again afterwards without turning anything on.
- [ ] An endpoint belongs to whoever last turned notifications on there and leaves its earlier owner. Nobody can list or remove another person's.
- [ ] A confirmed closed app (no longer shared, or another household's) removes the viewer's subscriptions. Spaces that are unreadable send nothing and remove nothing, for a member and for the author. A refused read does the same for the author, for whom it closes nothing.
- [ ] The accounts service gains a narrow view of the household's `apps` switch. The apps server alone may read it, on the viewer's assertion, and another caller is refused. It is kept and refreshed on a save as the spaces view is. Off or unreadable sends nothing and removes nothing, and open pages are unchanged.
- [ ] Session, access and the feature are judged after a send is asked for and before it leaves, so one that ends in between sends nothing.
- [ ] The skill states the limits, held to the shipped settings. The apps, accounts and household configuration rules are updated.
