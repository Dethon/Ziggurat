# 14: Jonas can build a notifying app from a plain request

**What to build:** Somebody asks for an app that tells them when something changes, and the agent has what it needs to build, check and publish one. The earlier tickets taught each new name as they added it. This one makes that teaching whole, and drives everything on a local stack. See the spec's "Deployment, teaching and vocabulary".

**Blocked by:** 05: Notifications are limited and stop when they should; 08: Many background scripts run without holding each other up; 11: A failed background script reaches the app's errors; 13: A check runs the background script twice

**Status:** ready-for-agent

- [ ] Read from start to finish, the skill covers choosing a source, what to compare, the interval, a quiet first look, when an ask is worth it, the limits, checking and how to read a failure. Its example script runs unchanged in the real runner, held by a test.
- [ ] The skill's description covers being told or notified by an app, without taking plain watch, schedule or reminder requests from their own skills. Both budgets are set to what is measured, with the reasons beside them.
- [ ] Every name, code and number the skill teaches is held to the code or the shipped settings.
- [ ] The glossary's **Built app** no longer says that one changes nothing, and **Background script** and **Apps runner** match what was built. The rules describe the shipped behaviour with no interim wording, the spec records what changed on the way, and no ADR is written.
- [ ] `dotnet test` passes whole, and its time is recorded against the roughly 90 seconds before.
- [ ] On a local stack with the real containers, a home with a test sensor and a stand-in public site: one person builds and shares an app, and **another** turns on its notifications. A sensor change and a page change each notify that second person alone with the app closed. The site's address must pass the public-address rule, which is not relaxed to make this work. If no such site can be used, the fetch half is driven in 15, and Comments say so.
- [ ] The same pass covers signing out, unsharing, turning the `apps` feature off and on, a rollback, and a restart. Defects found are fixed with a failing test first. Results go under Comments.
- [ ] No test or pass makes a paid model call without the user asking. An eval scenario for this is offered, not run.
- [ ] Comments list the deployment steps in order, with the images to build (the base image first) and what a rollback does: an older apps server refuses a manifest naming `background`, so an app published with one does not open until the server moves forward.
