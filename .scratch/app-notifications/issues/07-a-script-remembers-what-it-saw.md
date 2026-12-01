# 07: A background script remembers what it saw

**What to build:** A script compares this run with its last one, so it notifies when something changes and not each time it looks. What it saves belongs to one viewer of one app, and the author never sees it. See the spec's "The client library", "The timer" and "Storage and privacy".

**Blocked by:** 06: A background script reads the household and notifies while the app is closed

**Status:** done

- [x] `apps.state.get()` and `apps.state.set(value)` keep one JSON value, null before the first save. One over 64 KB or that is not JSON is refused with the envelope, and the old value stays.
- [x] With the fake clock: a first look notifies nobody, an unchanged value notifies nobody, and a change notifies once.
- [x] State is saved only when a run ends normally. A run that throws, is killed, loses its connection or is stopped by a restart leaves the old value whole.
- [x] If no device took a notification, the call fails, so a script that leaves its state alone tries again at its next run. A test shows it.
- [x] State is separate for each app and viewer. It is never served, listed, committed, counted toward the quota, or put in logs, metrics or the errors file, and the author cannot read a member's.
- [x] Turning off or losing the last device, by any route, deletes the state and the next run, even while a run is under way: that run cannot bring it back. Deleting the app deletes it all.
- [x] The skill teaches state with a first look that stays quiet. The skill tests and snapshot pass.

## Comments

**Done 2026-11-30.** What later tickets build on:

- **`RunState`** (`BackgroundStates.Open`) is what one run holds: what it sets is its own until `KeepAsync`, which only
  an end of `done` reaches. 13's check needs the same get and set over a value of its own that is never kept.
- **A run opens its state before its person is judged.** A last device lost after that ends the state. Opening it
  afterwards would miss one lost in between.
- **Every change of devices goes through `NotificationDevices.ChangeAsync`**, which forgets the state of whoever it
  leaves with none, before and after it writes. If the server stops between the two, the person has a device and
  an empty state, never state left for nobody.
- **There is no next run to delete**, since 06 works it out.
- **`apps.CallError`** (`operation`, `errorCode`, `retryable`, `hint`, `envelope`) is thrown by the calls a page has no
  form of. 09's fetch uses it too (`its(...)` in `ScriptLibrary`).
- **`ScriptLibrary.Members`** lists what `apps` has. A test reads it back from the real runner, and the skill test
  checks the guide's "Working while closed" section against it, separately from the page's library.
- **`KeptList`** now holds the file code that devices, counts and ask counts each had a copy of.
- **`AppsBackgroundDriver`** is the tests' shared setup. `RecordingRunner.FromRunner` acts while a run is under way.
- **15 rules were each broken on purpose: 14 were caught.** The other only matters when an app is deleted between a
  list being read and written, so `KeptListTests` was added to test that directly. It was not broken again after.
