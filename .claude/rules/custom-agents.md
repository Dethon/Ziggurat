---
paths:
  - "Agent/App/AgentApi.cs"
  - "Infrastructure/Agents/CustomAgentRegistry.cs"
  - "Infrastructure/StateManagers/RedisCustomAgentStore.cs"
  - "Domain/Contracts/ICustomAgentStore.cs"
  - "Infrastructure/Agents/AgentDefinitionProvider.cs"
  - "Tests/Integration/Agents/CustomAgentRegistryTests.cs"
  - "Tests/Unit/Agent/AgentApiTests.cs"
---

# Custom agents

- **`/api/agents*` is not behind the session check**: it wants **both** SexyTime's secret and a verified `sexytime` assertion; the secret alone is 401.
- **It never reads `X-Ziggurat-User` or a `userId`**: nothing strips headers on this route.
- A custom agent resolves only for its owner, household **and** person.
