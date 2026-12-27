---
paths:
  - "Domain/Security/Signing/Delegation.cs"
  - "Domain/Security/Delegat*.cs"
  - "Domain/Contracts/IDelegationStore.cs"
  - "Domain/DTOs/Channel/FireDelegation.cs"
  - "Domain/Channels/FireReports.cs"
  - "Domain/Monitor/ConversationGroup*.cs"
  - "Domain/Monitor/TurnRefusals.cs"
  - "Domain/Tools/**/*Delegation.cs"
  - "Mcp.Hosting/DelegationStoreTools.cs"
  - "Infrastructure/Agents/Mcp/SigningClientTransport.cs"
  - "Infrastructure/Agents/Mcp/Redelegation.cs"
  - "Agent/Commands/**"
  - "McpServer*/**/*DelegationStore.cs"
  - "McpServer*/**/*WatchFire*.cs"
  - "McpServerWebSearch/Handoff/LoginWake.cs"
---

# Delegations

## Deferred turns

A schedule's fire, a login wake or a watch's fire acts for a person only on a **delegation**: signed by the agent while that person's turn wrote the object, over a digest of its description.

- **The description is computed on both ends by one Domain function per kind** (`ScheduleDelegation`, `WatchDelegation`, `LoginDelegation`); any drift makes the fire act for nobody. The traps: a watch naming no `deliverTo` takes its writer's origin (a schedule never does); a `runAt` with no offset is read in the household's zone, and in compose's `TZ`, which must be the scheduling server's, where it has none; a watch file is taken without the mount's line numbers.
- **`Content` is the object's own words; anything learned at fire time is `FireReport`**, framed only after the check.
- The transport strips both `_meta` keys from every call, so no model or caller can plant one.
- **A built app's ask delegates nothing; its page's own write does** (`DelegatedWrites.MayBeLeftBy`).
- **Each object `delegations_list` answers names its agent, and on a shared server its household**: one left out makes that household's agents unremovable (`AgentFireCounter`).
- Every write replaces the stored delegation (none clears it). `CreatedBy` is never what a fire acts as.
- **A suspended household, disabled member or unreadable standing is refused, not run as nobody**: a nobody fire still speaks on the home's agent. Only integrity refusals run as nobody. A refused fire still counts as emitted.
- **Delegations hold only against an honest server**: they bound *what* a fire does, never *whether* or *when*.

## The commands

- **Order: `rotate-signing-key`, `redelegate`, then `retire-signing-keys`** (after call-token lifetime plus skew). Losing the agent key volume invalidates every delegation until `redelegate`. A provided key (`SIGNING__PRIVATEKEY`) is never rotated.
- A watch whose writer names no account is offered as the household's longest-standing enabled owner (user's decision, 2026-11-04).
