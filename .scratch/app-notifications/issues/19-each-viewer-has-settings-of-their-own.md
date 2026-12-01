# 19: Each viewer has settings of their own

**What to build:** what a person picks in an app (a level, hours) is kept for them alone, and both the app's page and its background script go by it. Two people using one app can have different levels.

**Blocked by:** 18: What a real build and a cold runner showed

**Status:** done

- [x] A page reads and saves its viewer's settings, and their background script reads them and can't change them. Two people with different levels are each held to their own
- [x] Nobody else is shown them, the author included. No request says whose they are
- [x] Turning notifications off and on again keeps them. They go when the page saves `null`, with the app, and when its person is found to have lost the app
- [x] The author's preview has its own, so a draft never changes what the published app goes by
- [x] A check saves nothing real. Its page and script start from the app's `checks/settings.json`, or from `null`
- [x] A refused save is in the app's errors with nothing of what was picked
- [x] The skill teaches them instead of 18's shared file, held to the code by a test. The full suite passes

## Comments

**Built on 2026-12-01**, at the user's word. It is `apps.settings`: `get` and `set` in the page, and `get` alone in a script. A script still changes nothing.

**What was decided:**

- **Not part of notifications.** A script's state is forgotten when its person turns notifications off. Settings are not: somebody picks a level once, often before they turn anything on.
- **Losing the app has a step of its own** (`AccessEndings`). It shared one with turning notifications off, which would have forgotten settings too.
- **Only people with notifications on are checked for having lost an app.** Anybody else's settings stay, read by nobody, until the app is deleted or they can open it again. So after an app is unshared and shared again, some people can find their settings gone and others still have theirs.
- **No approval.** Settings change nothing in the household and reach nobody but the viewer, so they need no `writes`.
- **The last save wins.** The skill has a page lay what changed over a fresh `get`, so two open devices rarely undo each other's changes. Nothing enforces that.
- **Limits:** 16 KB for each person and app, and 30 saves a minute for each session.

**A check still can't make every script tell.** `checks/settings.json` gets a script past waiting for a choice. One that is quiet on its first look and without a change still tells in neither run. The skill says so, and to send the same notification from an assertion.

**Rolling back `mcp-apps`:** a page or script that uses `apps.settings` fails on the older server until it goes forward again. Saved settings stay on disk, but count toward the app's 50 MB there.

**A refused save in a check** counts as a failed request and as the console error Chromium logs for it, as any other failed request does. Neither fails the check.

**Not done:** no model has built an app with this text.

**Tests (2026-12-01):** each step's tests were written first. The browser tests first failed on a mistake in their own setup, so they were shown to catch
two deliberate breaks of the page's library. Four more breaks were each caught: a preview sharing the published app's settings, people known by household
alone, two saves at once, and the app's worker free to keep them. The final full suite, on `2fea94d4b`, had **13,257 passed, 0 failed and 226 skipped, in 2:36**.
The two full runs before it had four failures, all in different tests. None was in code this ticket changed:

- **Fixed:** `TextSearchToolTests`' memory test measured the whole suite's heap, so what other tests held counted as the search's. Beside a test that
  held memory it failed 3 times out of 3. It now runs alone, after everything that runs in parallel, and passed 3 out of 3 beside the same test. It still catches a
  search that reads the whole file.
- **Open, and from `master`:** `OutpostTunnelTests.AnOutpostsTunnel_IsRecordedOpeningAndClosing` takes either about 2 seconds or about 61, and waits 60. A closed
  tunnel may sometimes wait out its whole hold before its closing is recorded. Nobody has looked into why.
- **Open, and from `master`:** `TunnelResumeTrustTests.TheIdATunnelIsCarriedOnBy_IsWrittenNowhere` threw inside its own clean-up (`TunnelPeer.DisposeAsync`).
  It then passed 6 times out of 6.
- **Open, in this branch's runner:** in `AnswersAScriptNeverReads_EndTheRun_PastTheirBound`, the script after it printed nothing. The test took 6 seconds, which fits
  the runner's 5-second wait for free memory, but that is not proven. It then passed 12 times out of 12 alone or beside 32 busy cores, and 8 out of 8 in its whole
  class. It now says how that script ended. On the timer, a run that never started is tried again at the next poll.
