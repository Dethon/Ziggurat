---
paths:
  - "Domain/Security/Signing/Delegation.cs"
  - "Domain/Security/DelegationVerifier.cs"
  - "Domain/Security/DelegatedObject.cs"
  - "Domain/Security/DelegatedWrites.cs"
  - "Domain/Contracts/IDelegationStore.cs"
  - "Domain/DTOs/Channel/FireDelegation.cs"
  - "Domain/Channels/FireReports.cs"
  - "Domain/Monitor/ConversationGroup*.cs"
  - "Domain/Monitor/TurnRefusals.cs"
  - "Domain/Monitor/ChatMonitor.cs"
  - "Domain/Tools/Scheduling/Vfs/ScheduleDelegation.cs"
  - "Domain/Tools/HomeAssistant/Vfs/WatchDelegation.cs"
  - "Domain/Tools/Sugary/Watches/GlucoseWatchDelegation.cs"
  - "Domain/Tools/Web/LoginDelegation.cs"
  - "Mcp.Hosting/DelegationStoreTools.cs"
  - "Mcp.Hosting/CallTurn.cs"
  - "Infrastructure/Agents/Mcp/SigningClientTransport.cs"
  - "Infrastructure/Agents/Mcp/CallTokens.cs"
  - "Infrastructure/Agents/Mcp/McpFileSystemBackend.cs"
  - "Infrastructure/Agents/Mcp/Redelegation.cs"
  - "Agent/Commands/AgentCommand.cs"
  - "Agent/Commands/CommandServers.cs"
  - "McpServerScheduling/Services/ScheduleDelegationStore.cs"
  - "McpServerHomeAssistant/Services/WatchDelegationStore.cs"
  - "McpServerHomeAssistant/Services/WatchFiredEndpoint.cs"
  - "McpServerHomeAssistant/Services/WatchFire.cs"
  - "McpServerSugary/Glucose/GlucoseWatchDelegationStore.cs"
  - "McpServerSugary/Glucose/GlucoseWatchFire.cs"
  - "McpServerWebSearch/Handoff/LoginWake.cs"
  - "Tests/TestDelegations.cs"
---

# Delegations

## Deferred turns

A schedule's fire, a login wake or a watch's fire acts for a person only on a **delegation**: signed by the agent's key while that person's turn's call wrote the object, over a digest (`dig`) of the object's description.

- **The description is computed on both ends by one Domain function per kind** (`ScheduleDelegation`, `WatchDelegation`, `LoginDelegation`); any drift makes the fire act for nobody. The ends must agree on:
  - a watch naming no `deliverTo` (`WatchDelegation.OriginDelivery`, in `DelegatedWrites.Of`, `HaWatchFileSystem`, `SugaryWatchFileSystem`) — a schedule never takes its writer's origin;
  - a runAt with no offset, read in the agent's zone — compose's shared `TZ` must make it the scheduling server's;
  - a watch file read before an edit is taken without the mount's line numbers (`DelegatedWrites.FileText`).
- **`Content` is the object's own words; anything learned at fire time is `FireReport`**, framed by the group only after the check (`FireReports.Frame`). A watch's callback names its `promptIndex` and the server asks the prompt as the home keeps it, so a forged post's words are only ever report.
- **The transport strips both `_meta` keys from every call** and signs a delegation only for a person, so no model or caller can plant one.
- **A built app's ask delegates nothing; its page's own write does** (`DelegatedWrites.MayBeLeftBy`, decided from `ConversationContext`, never the identity — both are on the `apps` channel). An app turn's later-turn write is unsigned, refused by the mount proxy and by the approval client; a page's write (`OutsideATurn`) is signed as its viewer.
- **A delegation also says where its fires work** (`Workspace`: the conversation the writing turn's sandbox workspace is; `.claude/rules/sandbox.md`). `redelegate` copies it from the token it replaces. No server keeps it outside the token.
- Every write replaces the stored delegation (none clears it). `Schedule.CreatedBy` is never what a fire acts as.
- **The household decides after the delegation** (`person-assertions.md`, "Disabled members"): a suspended household, disabled member or unreadable standing is **refused, not run as nobody** — a nobody fire still speaks on the home's agent. Only integrity refusals (`DigestMismatch`, `WrongKind`, forgery) run as nobody.
- A refused fire still counts as emitted: the cron advances, a one-shot is deleted.
- **Delegations hold only against an honest server**: they bound *what* a fire does, never *whether* or *when*; a lying server can replay a deleted object's delegation or get one over its own read answer.

## The commands

`rotate-signing-key`, `redelegate [--yes]`, `retire-signing-keys [--force]` run instead of the agent.

- **Order: rotate, then redelegate, then retire** (after call-token lifetime plus skew). Retire refuses while a stored delegation is an earlier key's or a server was not asked.
- `delegations_list`/`delegations_replace` are stripped from every model's tool list (`ThreadSession`).
- A provided key (`SIGNING__PRIVATEKEY`) is never rotated or retired; every verb exits 1.
- A watch whose writer names no account is offered as the household's longest-standing enabled owner (user's decision, 2026-11-04). Losing the agent key volume invalidates every stored delegation until `redelegate`.
