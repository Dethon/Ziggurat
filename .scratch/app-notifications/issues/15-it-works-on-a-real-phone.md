# 15: It works on a real phone

**What to build:** Once the user has decided to deploy, both of their examples work on a phone: a Home Assistant sensor and a change on a public page, in an app somebody other than the person notified built. Automated browser tests cannot tap a notification, and a real push service behaves in ways DevTools does not. See the spec's "Further Notes".

**Blocked by:** 14: Jonas can build a notifying app from a plain request, 16: An app's notifications go through WebChat, 17: The timer stays fair and fast, and scripts decide without the assistant, and 18: What a real build and a cold runner showed

**Status:** ready-for-human

- [x] The user has approved the deployment, which follows 14's steps, with a backup and rollback images taken first. Afterwards the proxy's running configuration is compared with the file.
- [ ] On the deployment's host, the runner starts with its limits in force and can reach nothing but what it should. 01's memory gate is run again there, **on a copy of the runner away from the live one, on a Deno nothing has read, and with its disk reads capped** (18).
- [ ] On an Android phone with WebChat's notifications on, the app's button turns its notifications on with no prompt. With the app closed, a sensor change and a page change each arrive from WebChat, starting with "App · " and the app's name.
- [ ] Somebody with WebChat's notifications on nowhere is told so by the app. Its link opens WebChat, and once WebChat's are on, the app's button works.
- [ ] A tap opens the app at the right place and leaves WebChat's window where it was, whether the app was closed or open. What opens it (the installed app or the browser) is recorded. A newer notification with the same tag replaces the older one, and no chat's.
- [ ] The person who built the app receives nothing meant for the other.
- [ ] Turning the app's notifications off, turning WebChat's off in the browser, and signing out each stop them. Turning WebChat's back on brings the app's back with no tap in the app.
- [ ] If someone has an iPhone, the same is tried there with WebChat installed, where its notifications need that. If not, Comments say it was not tested.
- [ ] How late each alert was, and what the dashboard's Background page shows of a day (runs, the share of the runner's time, run time, delay and time-outs), are recorded under Comments. Defects found become tickets.

## Comments

**Deployed on 2026-12-01** at the user's word, with 14's steps: `701c40435`, then the runner alone from `ac58ec739` (18). First, the
databases, the apps, Redis and the settings were backed up, and an image for each of the 31 services was tagged. For 14 of those, Docker no longer had
the image that was running, so its `:latest` was tagged instead: it was from the same build. Nothing has been rolled back. The user had those images deleted later that day, so going back now means building the old commit again.

- **The runner, as it runs:** 352 MiB with no swap, `memlock` 128 MiB, `oom_score_adj` -1000, 4,096 pids, a read-only filesystem, no capabilities,
  mounts or ports. It shares its internal network with `mcp-apps` alone, cannot reach the internet, and answers `mcp-apps`.
- The proxy's running configuration matches its file. WebChat, the dashboard and its Background page load, and WebChat's worker
  knows apps' notifications. A real page opened in the rebuilt browser. All seven of the home kit's servers were connected,
  and no service logged a warning or an error in the four minutes before that check.
- **The memory gate there was short:** 183 rounds on the first launcher and 51 on the one now running, each on a copy of the runner that was the first
  to read its Deno, with disk reads capped. All passed. All 6,060 rounds on the one now running passed on another machine (18).
- **Deployed again later that day** from `933304ad9` (18), first `mcp-apps` alone and then with the full script. It ended without an error and replaced 24
  containers. Afterwards all 37 were running, none had restarted, the proxy matched its file, and the seven kit servers' tunnels were admitted again.
  Sugary's database passed its check, and its readings had no gap across the restart.
- The box above stays open until its full gate is run there, and everything that needs a phone is still to do.
