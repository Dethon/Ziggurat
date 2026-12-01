# 15: It works on a real phone

**What to build:** Once the user has decided to deploy, both of their examples work on a phone: a Home Assistant sensor and a change on a public page, in an app somebody other than the person notified built. Automated browser tests cannot tap a notification, and a real push service behaves in ways DevTools does not. See the spec's "Further Notes".

**Blocked by:** 14: Jonas can build a notifying app from a plain request, 16: An app's notifications go through WebChat, 17: The timer stays fair and fast, and scripts decide without the assistant, and 18: What a real build and a cold runner showed

**Status:** ready-for-human

- [ ] The user has approved the deployment, which follows 14's steps, with a backup and rollback images taken first. Afterwards the proxy's running configuration is compared with the file.
- [ ] On the deployment's host, the runner starts with its limits in force and can reach nothing but what it should. 01's memory gate is run again there, **on a copy of the runner away from the live one, on a Deno nothing has read, and with its disk reads capped** (18).
- [ ] On an Android phone with WebChat's notifications on, the app's button turns its notifications on with no prompt. With the app closed, a sensor change and a page change each arrive from WebChat, starting with "App · " and the app's name.
- [ ] Somebody with WebChat's notifications on nowhere is told so by the app. Its link opens WebChat, and once WebChat's are on, the app's button works.
- [ ] A tap opens the app at the right place and leaves WebChat's window where it was, whether the app was closed or open. What opens it (the installed app or the browser) is recorded. A newer notification with the same tag replaces the older one, and no chat's.
- [ ] The person who built the app receives nothing meant for the other.
- [ ] Turning the app's notifications off, turning WebChat's off in the browser, and signing out each stop them. Turning WebChat's back on brings the app's back with no tap in the app.
- [ ] If someone has an iPhone, the same is tried there with WebChat installed, where its notifications need that. If not, Comments say it was not tested.
- [ ] How late each alert was, and what the dashboard's Background page shows of a day (runs, the share of the runner's time, run time, delay and time-outs), are recorded under Comments. Defects found become tickets.
