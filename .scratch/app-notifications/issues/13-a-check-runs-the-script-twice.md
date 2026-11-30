# 13: A check runs the background script twice

**What to build:** A check runs the app's background script before anyone relies on it, in the runtime that will run it. The second run starts from what the first saved, so a script that notifies on its first look, or again with no change, shows up at once. See the spec's "Checks".

**Blocked by:** 07: A background script remembers what it saw; 09: A background script follows a public page; 10: A background script asks the assistant, which changes nothing through files or actions; 12: A check shows what a page would have sent

**Status:** ready-for-agent

- [ ] A check of an app with a background script runs the working tree's script twice in the real runner, once a check and not once a viewport. The first run starts from empty state and the second from what the first saved. Nothing is left afterwards, and real state is never read or changed.
- [ ] Both act as the check's person on its own call token, never renewed and never an assertion, under the tree's manifest. They work before the app is published and with nobody subscribed.
- [ ] Reads and fetches are real and under the same rules. Notifications are judged and mocked, nobody is notified and no real limit is used.
- [ ] Asks are real and counted, so both runs may make the same one. **Their file writes and `exec` are refused as on the timer, not mocked**, although a check's page asks are mocked. The agent must tell the two apart on what it verified.
- [ ] The report gives each run's ending, console, error, refused calls and mocked notifications. The summary lists failures and mocked notifications for each.
- [ ] A run that fails or is stopped makes the check exit 1. A refused call the script handles does not. If the first run does not end normally, the second starts from empty state, and the report says so.
- [ ] The runs go ahead of the timer's waiting runs but never stop one under way. Waiting counts against the check's deadline, and the report says how long they waited and when a run was cut short or never started. Without a runner, the check says that the script could not be run and does not pass.
- [ ] A check's failed run is in its report and not in the app's errors.
- [ ] The skill teaches the two runs and that their asks may be made twice. The skill tests and snapshot pass, and the apps rules are updated.
