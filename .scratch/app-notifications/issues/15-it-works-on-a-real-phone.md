# 15: It works on a real phone

**What to build:** Once the user has decided to deploy, both of their examples work on a phone: a Home Assistant sensor and a change on a public page, in an app somebody other than the person notified built. Automated browser tests cannot tap a notification, and a real push service behaves in ways DevTools does not. See the spec's "Further Notes".

**Blocked by:** 14: Jonas can build a notifying app from a plain request

**Status:** ready-for-human

- [ ] The user has approved the deployment, which follows 14's steps, with a backup and rollback images taken first. Afterwards the proxy's running configuration is compared with the file.
- [ ] On the deployment's host, the runner starts with its limits in force and can reach nothing but what it should. 01's memory gate is run again there, **on a copy of the runner away from the live one**.
- [ ] On an Android phone with the app installed, turning notifications on prompts only after a tap. With the app closed, a sensor change and a page change each arrive with the app's icon and words.
- [ ] A tap opens the app at the right place, both from closed and when it is already open. A newer notification with the same tag replaces the older one.
- [ ] The person who built the app receives nothing meant for the other.
- [ ] Turning notifications off, blocking them in the browser and signing out each stop them.
- [ ] If someone has an iPhone, the same is tried there with the app installed, and before installing it the app explains what is needed. If not, Comments say it was not tested.
- [ ] How late each alert was, and the runner's and agent's load over a day, are recorded under Comments. Defects found become tickets.
