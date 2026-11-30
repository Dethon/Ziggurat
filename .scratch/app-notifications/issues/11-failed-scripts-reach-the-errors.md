# 11: A failed background script reaches the app's errors

**What to build:** When a background script fails, the app's errors say so and the agent can fix it. An author learns no more about another member's failed run than they already would from that member's page error. See the spec's "Storage and privacy".

**Blocked by:** 06: A background script reads the household and notifies while the app is closed

**Status:** ready-for-agent

- [ ] A script that throws, has a syntax error, is stopped for its time, memory, calls or output, or loses its runner is an errors entry of kind `background`. It says which of these happened and names the commit. A skipped run is not a failure.
- [ ] The author's own entry keeps the message and stack, bounded as page errors are, with line numbers that match their script and not the bootstrap.
- [ ] Another member's is reduced: how it ended, a standard error name, and places in the script the server can check. There is no message, console output, state, fetched text or notification text. A test puts a secret in each and finds it nowhere.
- [ ] A repeat of the same failure of one commit and viewer is limited, so a 5-minute script does not push other entries out. A different failure still appears.
- [ ] The operator sees a household error under the app's own household, with no member's text.
- [ ] The page cannot post an entry of this kind, and a deleted app's is dropped.
- [ ] The skill teaches the entry. The skill tests and snapshot pass, and the apps rules are updated.
