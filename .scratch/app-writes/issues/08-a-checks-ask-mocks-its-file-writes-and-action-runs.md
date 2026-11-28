# 08: A check's ask mocks its file writes and action runs

**What to build:** An app that asks the agent to act is also safe to check. In a check's app turn (the turn arrived with a check call token), the agent's file tools' writes and action runs get the same validated no-op as ticket 06, decided in the tool pipeline from the turn's options and never from ambient state. A command line that is no bare action is refused in a check's ask. Other MCP tools run as today. On the preview, the ask's answer carries the writes it mocked (operation, path, words), as it carries `reply` and `failure`, and the check report lists them under that ask. See spec "The mock" and "The check's report".

**Blocked by:** 06, 07

**Status:** ready-for-agent

- [ ] `AppTurnAgentTests`: a check's ask whose model (FakeOpenRouter) creates a timer and runs an HA action gets `mocked: true` results, and nothing changes.
- [ ] A check's ask exec that is no bare action is refused with an app-specific refusal.
- [ ] The same ask outside a check writes for real, and still never a schedule, watch or login.
- [ ] The preview's ask answer carries the mocked writes; the published origin's never does.
- [ ] The check report lists an ask's mocked writes under that ask, with a summary line each.
