---
paths:
  - "Domain/Channels/**"
  - "Domain/Monitor/**"
  - "Domain/DTOs/Channel/**"
  - "Mcp.Hosting/*Channel*.cs"
  - "McpChannel*/McpTools/**"
  - "McpChannel*/Services/**"
  - "McpChannel*/Modules/**"
  - "Infrastructure/Clients/Channels/**"
  - "Agent/App/Channel*.cs"
  - "Agent/App/ChatMonitoring.cs"
  - "Agent/App/AlertRinging.cs"
  - "Agent/App/TopicMintingApi.cs"
  - "Agent/App/PromptPrimingApi.cs"
  - "Agent/Modules/AlertModule.cs"
---

# Channels

A new transport is a new channel server and no agent change; `ChannelProtocol` is the one spelling of the wire.

- **`McpChannelConnection.SendReplyAsync` hand-builds its arguments** (per-chunk hot path): a property added to `SendReplyParams` goes into that dictionary in the same change.
- Liveness is the return value of emitting, never a separate property.
- **A batch is handed out until its poller says it arrived.** `channel_receive`'s `poller`/`received` stay optional; no timer.
- **Which agent answers is configuration, never array order.** A refusal added to `RefusalAnswers` is taught to voice's `SpokenRefusals`.
- **A turn's agents are its household's** (`HouseholdAgentCatalogue`), never the registered catalogue, even while that household is unreadable.
- `MonitorFault.IsFatal` names only values the code cannot use, never a dependency that is down.

## Connections

- **A dialled server's calls have no HttpClient timeout**: an approval waits on a person. A cut-off reply is never resent (it may have arrived).
- **On a paused tunnel what continues something waits, and what would start something is answered not connected** (ADR 0011).
- **Anything picking a connection by channel id picks it by household too** (`HouseholdChannels.Serving`/`Find`).
- `showsToolCalls` defaults off: a channel server that does not know those kinds refuses the whole `send_reply`. An `attachOnly` channel never mints the primary target.
- **A channel hears of a tool call by the reply alone** (ADR 0018); `request_approval` only asks.
- What a reply said before a call goes out when the call arrives: on Telegram as its own message (user's decision, 2026-12-11), by voice once a turn.
- Dialling a dual-role server as a tool server does not route its channel: `agentDefaults` alone does.

## Approvals and alerts

- An approval's `Screen` carries codes, never prose; a channel skips an unknown one.
- **An approval or alert is offered on the deployment's channels and its household's own only**; whoever sees all is never offered another person's question.
- **The anchor, the channel the turn in flight delivers to, is authoritative**: its answer, refusal and time-out settle every offer.
- **A person can skip their approvals in a conversation** (`IApprovalWaivers`; user's decisions, 2026-12-28): the whitelist and the exec screen are both skipped until they turn it off, for their own turns alone in a shared one. A call as them on a site is still asked about. The channels write the same store the agent reads, so a waiver given while a question waits lets it through as `AutoApproved`, which is nobody's answer.
- **A call asked about each time** (`AskedEachTime`; user's decision, 2026-12-31) is let through by no whitelist, remembered yes or waiver, and a fire's asks too, on the channel it delivers to. A channel offers a yes and a no alone (`IsRememberable`, `IsWaivable`). `asMe` is not one: its yes covers a site, and a fire skips its question.
- Such a call shows what it would do (`ToolApprovalRequest.Shows`) in place of its arguments, and a channel that cannot show all of it says how much it leaves out. **It is never asked by ear**: a turn spoken to a satellite and a worker's are refused with the draft left ready, and WebChat's voice mode leaves the question to its card.
- `ask_question` is asked of the anchor alone. A turn spoken to a satellite asks nobody, wherever it anchors (user's decision, 2026-12-14); its group is built without `ask` for life. An answer counts only while its asker's standing reads Active.

## Turns

- **The agent believes only a turn's assertion** (`person-assertions.md`), verified before queueing; nothing decides by `Principal.UserId`.
- **Standing is asked for every message**, never at build, since a group outlives its turns. A household unreadable just now is refused, never let through and never called suspended.
- `ResponseFormat` is read off the turn's own user message only, so a worker never inherits it (ADR 0044).
- **`AppTurn` is a built app's ask** (`apps.md`, "App asks"): believed only from the deployment's `apps` endpoint, admitted on a person's assertion or a check's token, never both. No topic, workers or memory. Nobody is asked about its calls: one that would be asked is refused as its tool result.
