# 07: A background script remembers what it saw

**What to build:** A script compares this run with its last one, so it notifies when something changes and not each time it looks. What it saves belongs to one viewer of one app, and the author never sees it. See the spec's "The client library", "The timer" and "Storage and privacy".

**Blocked by:** 06: A background script reads the household and notifies while the app is closed

**Status:** ready-for-agent

- [ ] `apps.state.get()` and `apps.state.set(value)` keep one JSON value, null before the first save. One over 64 KB or that is not JSON is refused with the envelope, and the old value stays.
- [ ] With the fake clock: a first look notifies nobody, an unchanged value notifies nobody, and a change notifies once.
- [ ] State is saved only when a run ends normally. A run that throws, is killed, loses its connection or is stopped by a restart leaves the old value whole.
- [ ] If no device took a notification, the call fails, so a script that leaves its state alone tries again at its next run. A test shows it.
- [ ] State is separate for each app and viewer. It is never served, listed, committed, counted toward the quota, or put in logs, metrics or the errors file, and the author cannot read a member's.
- [ ] Turning off or losing the last device, by any route, deletes the state and the next run, even while a run is under way: that run cannot bring it back. Deleting the app deletes it all.
- [ ] The skill teaches state with a first look that stays quiet. The skill tests and snapshot pass.
