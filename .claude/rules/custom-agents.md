---
paths:
  - "Agent/App/AgentApi.cs"
  - "Infrastructure/Agents/CustomAgentRegistry.cs"
  - "Infrastructure/StateManagers/RedisCustomAgentStore.cs"
  - "Infrastructure/Agents/AgentDefinitionProvider.cs"
---

# Custom agents

- **`/api/agents*` is not behind the session check**: it wants **both** SexyTime's secret and a verified `sexytime` assertion, and never reads `X-Ziggurat-User` or a `userId` (nothing strips headers there).
- A custom agent resolves only for its owner, household **and** person.
