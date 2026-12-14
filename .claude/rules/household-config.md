---
paths:
  - "Accounts/Configuration/**"
  - "Accounts/Internal/HouseholdConfiguration.cs"
  - "Accounts/Internal/InternalCallers.cs"
  - "Accounts/Commands/HouseholdConfigCommands.cs"
  - "Domain/DTOs/Household/**"
  - "Domain/Contracts/IHouseholdConfiguration.cs"
  - "Infrastructure/Clients/Accounts/HouseholdConfigurationClient.cs"
  - "Infrastructure/Clients/Accounts/AccountsClientConfig.cs"
  - "Tests/Integration/Accounts/HouseholdConfiguration*"
  - "Mcp.Hosting/CallHousehold.cs"
  - "Domain/Contracts/ICallHousehold.cs"
  - "Tests/Integration/McpServers/CallHouseholdTests.cs"
  - "Accounts/Internal/HouseholdConfigSeedApi.cs"
  - "Domain/Agents/HouseholdAgents.cs"
  - "Domain/Contracts/IHouseholdAgentSource.cs"
  - "Domain/DTOs/SharedServers.cs"
  - "Infrastructure/Agents/HouseholdAgentSource.cs"
  - "Agent/App/ChannelAgentCatalogs.cs"
  - "HouseholdMigration/Home/**"
  - "HouseholdMigration/Steps/HomeConfiguration.cs"
  - "HouseholdMigration/Steps/HomeKeys.cs"
  - "Domain/DTOs/ModelPayer.cs"
  - "Infrastructure/Memory/PaidChatClients.cs"
---

# Household configuration

## Sections

- A section never saved reads as its defaults, never 404. A problem names the field, never its value.
- **Schema changes append a new `SectionSchema` step; an old step is never edited** (stored rows and operators' files were written by it). A newer version than the code knows is refused.
- A seeded definition is read by System.Text.Json, not the binder: a provider threshold is an object, not `appsettings.json`'s bare number.
- **`chatGptPlan` is written by signing in alone** and is in no list of sections an operator's file or command may carry; a token refresh is saved without an announcement, or every reader would drop its cache each time.

## Secrets

- Sealed blobs are bound to household + section + field. **A secret moves only as a plain value** (in a schema step, or entered again).
- **The master key goes to accounts alone**; empty means no household secrets (smoke, E2E). Losing it loses them all.
- Rotation rewraps data keys only, in one transaction; **the previous key goes on stdin, never the command line**.

## Who reads what

- **Each view is answered only to its callers** (`InternalCallers`' table). A secret appears only in its own server's view, never sent sealed.
- **The household comes from something signed, never a parameter.** A shared server presents one proof and names no household: a call token **for its own audience**, an assertion on its own channel, or (scheduling alone) a schedule's delegation.
- Exceptions: the agent names the household by id but proves it is the agent with its own token, since SexyTime holds `CALLERS__agent` too; `telegram-bots` and `sugary-off` (ids only) take no proof.
- Refusals never carry a secret; 400/404 is a refusal, 503 an outage.

## The agents a household runs

- **`lemonade` is never a tool server** (it is the kit's forwarder).
- **The household's zone stamps every turn**: a host-zone stamp beside a household-zone prompt gives the model two clocks.
- **Tool rounds are unbounded by default** (user, 2026-11-27: a fixed 50 stopped app-building turns mid-work). A call past the bound is answered "Not run", never kept without a result.
- A feature turned off withholds its `SharedServers` address from every definition and worker.
- **An own server reaches a turn only where the household set it up** (a live credential; never a machine's `outpost-<NAME>`), checked at every turn's start, never baked into a definition. A worker reaches no server its parent does not name, shared or own; the worker profile names all of the jonas template's.
- A turn acting for nobody runs the home's agents and reaches no household's servers.

## Who pays for a household's model calls

- **`HouseholdAgents.Payer` is the one rule.** A household's own key pays, **the home's too, ahead of the deployment's** (user, 2026-11-13).
- **The key travels as plain data, never ambient**; `ModelKey` prints as nothing and is never serialised.
- Nothing spends on another household's key; a shared server's Jev uses the server's own.

## Saves are announced; readers keep briefly

- A reader hearing any announcement drops **everything** it kept of that household. A save stands even if nobody was told (the command exits 1).
- An answer asked while a save was announced is returned but not kept. Idealista and Sugary get no Redis, deliberately (ADR 0043).

## A shared server's accessor

Tool code never holds the reader, only `Mcp.Hosting/CallHousehold.cs` (`CallHouseholdConformanceTests`). A refusal or outage is never a household with nothing set.

## Operator commands and seeding

- `set-household-config --file -` reads stdin, so no secret sits in a file in the volume.
- Seeding never overwrites a saved section; `keys` only gains missing keys.
- The hub proves with the **session refresh's** assertion, not the connection's (which lives ten minutes).
- Tests: pub/sub ignores the leased database; listen for your own household's saves only.
