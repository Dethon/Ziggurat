---
paths:
  - "Accounts/Configuration/**"
  - "Accounts/Internal/Household*.cs"
  - "Accounts/Internal/InternalCallers.cs"
  - "Accounts/Commands/HouseholdConfigCommands.cs"
  - "Domain/DTOs/Household/**"
  - "Domain/DTOs/SharedServers.cs"
  - "Domain/DTOs/ModelPayer.cs"
  - "Domain/Contracts/IHousehold*.cs"
  - "Domain/Contracts/ICallHousehold.cs"
  - "Domain/Agents/HouseholdAgents.cs"
  - "Infrastructure/Clients/Accounts/HouseholdConfigurationClient.cs"
  - "Infrastructure/Clients/Accounts/AccountsWire.cs"
  - "Infrastructure/Agents/HouseholdAgentSource.cs"
  - "Infrastructure/Agents/ChatClients/PaidChatClients.cs"
  - "Infrastructure/Agents/ChatClients/PayerFunds.cs"
  - "Mcp.Hosting/CallHousehold.cs"
---

# Household configuration

## Sections and secrets

- A section never saved reads as its defaults, never 404. A problem names the field, never its value.
- **Schema changes append a new `SectionSchema` step; an old step is never edited** (stored rows and operators' files were written by it).
- A seeded definition is read by System.Text.Json, not the binder: a provider threshold is an object, not `appsettings.json`'s bare number.
- **`chatGptPlan` is written by signing in alone**; a token refresh is saved without an announcement, or every reader drops its cache each time.
- Sealed blobs are bound to household + section + field: **a secret moves only as a plain value**. The master key goes to accounts alone; the previous key and any secret go on stdin, never the command line.

## Who reads what

- **Each view is answered only to its callers** (`InternalCallers`' table); a secret appears only in its own server's view.
- **The household comes from something signed, never a parameter**: a call token for the server's own audience, an assertion on its own channel, or the delegation of what it keeps (a schedule's, a glucose watch's). The agent names one by id but proves itself with its own token, since SexyTime holds `CALLERS__agent` too.
- 400/404 is a refusal (`HouseholdConfigRefusedException`), 503 an outage (`AccountsUnavailableException`, keys it could not fetch included); neither is ever a household with nothing set.
- A reader hearing any announcement drops **everything** it kept of that household; an answer asked while a save was announced is not kept. Idealista and Sugary get no Redis, deliberately.
- Tool code reaches it through `Mcp.Hosting/CallHousehold.cs` alone.
- The hub proves with the **session refresh's** assertion, not the connection's (which lives ten minutes).
- Tests: pub/sub ignores the leased database; listen for your own household's saves only.

## The agents a household runs

- **The household's zone stamps every turn**: a host-zone stamp beside a household-zone prompt gives the model two clocks.
- **Tool rounds are unbounded by default** (user's decision, 2026-11-27).
- `lemonade` is never a tool server.
- **An own server reaches a turn only where the household set it up**, checked at every turn's start, never baked into a definition; a worker reaches none its parent does not name.
- A turn acting for nobody runs the home's agents and reaches no household's servers.
- **`HouseholdAgents.Payer` is the one rule of who pays**: a household's own key, **the home's too, ahead of the deployment's** (user's decision, 2026-11-13). The key travels as plain data, never ambient. A shared server's Jev uses the server's own.
