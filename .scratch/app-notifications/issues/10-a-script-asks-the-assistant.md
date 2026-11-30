# 10: A background script asks the assistant, which changes nothing through files or actions

**What to build:** A script that needs judgment asks its building agent, as a page does, and uses the answer to decide whether to notify. Nobody is there, so the turn can write no file and run no action or command. See the spec's "Asks and writes".

**Blocked by:** 06: A background script reads the household and notifies while the app is closed

**Status:** ready-for-agent

- [ ] `apps.ask` in a script takes the page's text, schema, images and conversation, and answers with its results and envelopes. The app's instructions, approved servers, model and daily cap apply, and there is no chat and no memory.
- [ ] An ask counts in the same cap as the page's, and one past it is refused with `quota_exceeded`. Owners' caps apply.
- [ ] It counts against the run's deadline. A run that ends, is killed or loses its connection cancels its ask, naming the agent.
- [ ] A conversation continues only for the same app, viewer and building agent within its follow-up window.
- [ ] The app turn is marked as a background one. The agent believes the mark only where it believes an app turn, and the run's fresh `apps` assertion is still what proves the viewer.
- [ ] **In a background turn, each file tool that writes and `exec` as a whole are refused as a tool result, and the ask goes on.** This holds when the whitelist would allow the call, with a sandbox among the app's servers and however a call arrives. The mount proxy refuses behind it. Tests show that nothing changed.
- [ ] An ordinary ask writes as before, and a check's page ask is still mocked.
- [ ] Other MCP tools among the approved servers still run when they need no approval. The skill and the rules say so.
- [ ] The skill says to ask only after a change, with the sum behind it: every 5 minutes is 288 a day for one viewer, against a cap of 200 for the whole app. The skill tests and snapshot pass. The apps and channels rules are updated.
