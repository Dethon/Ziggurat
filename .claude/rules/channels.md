---
paths:
  - "Domain/Channels/**"
  - "Domain/Monitor/**"
  - "Domain/DTOs/Channel/**"
  - "Mcp.Hosting/**"
  - "McpChannel*/**"
  - "Infrastructure/Clients/Channels/**"
  - "Agent/App/ChannelAgentCatalogs.cs"
  - "Agent/App/ChannelConnectionHost.cs"
  - "Agent/App/ChatMonitoring.cs"
  - "Agent/App/AlertRinging.cs"
  - "Agent/App/TopicMintingApi.cs"
  - "Agent/App/ModelCapabilityRefresher.cs"
  - "Agent/Modules/InjectorModule.cs"
  - "Agent/Modules/AlertModule.cs"
  - "Agent/appsettings.json"
  - "Agent/Settings/AgentSettings.cs"
---

# Channels

A new transport is a new channel server and no agent change; `ChannelProtocol` is the one spelling of the wire.

- **`McpChannelConnection.SendReplyAsync` hand-builds its arguments** (per-chunk hot path): a property added to `SendReplyParams` goes into that dictionary in the same change, byte-identical to `ChannelProtocol.ToArguments`. No other call site copies this.
- Liveness is the return value of emitting, never a separate property: hand-copied emitters brought the stale-subscriber defect back.
- **A batch is handed out until its poller says it arrived.** `channel_receive`'s `poller`/`received` stay optional (`ChannelReceive_AnArgumentItDoesNotKnow_IsIgnored`); no timer. The agent keeps one `poller` across reconnects and names as `received` only a batch it dispatched whole.
- **Which agent answers is configuration, never array order**: `MultiAgentFactory` builds by id or refuses, never the first configured agent. A refusal added to `RefusalAnswers` is taught to voice's `SpokenRefusals`.
- **A turn's agents are its household's**; a turn acting for nobody reaches no household's servers unless it came through that household's own channel server or fire (`HouseholdChannels.HouseholdOfTurn`).
- A conversation group is anchored and built by its first turn (ADR 0006); anchor reuse is decided by identity, never a counter.
- `MonitorFault.IsFatal` names only values the code cannot use, never a dependency that is down (Redis, a channel): those are retried.
- `create_conversation` with `existingConversationId` is the turn-start announce, each channel's own meaning.

## Connections

- **A dialled server's calls have no HttpClient timeout**: an approval waits on a person, and the 100 s default refused every one. A failed probe loses no reply (`ReplyThroughAReconnectTests`); a cut-off reply is never resent (it may have arrived).
- **A channel whose tunnel is paused keeps its connection** (`TunnelledChannelPausedTests`, `ReplyDispatcherPauseTests`). What continues something (poll, `request_approval`, settling, a reply) waits; what would start something is answered not connected (ADR 0011). A health check its tunnel dropped under decides nothing; the relay's pings (10 s + 10 s) stay under `HealthCheckInterval` (30 s) (`TunnelPolicyFileTests`).
- **Anything picking a connection by channel id picks it by household too** (`HouseholdChannels.Serving`/`Find`), never reaching another household's. Not connected is five behaviours (ADR 0011); a server's tool set is fixed per connection generation (ADR 0012).
- **The registered catalogue is never read as a household's list**: a person's agents come from `HouseholdAgentCatalogue` on their own proof, never the registered list even while their household is unreadable; `OnAgentsUpdated` carries no list.
- `showsToolCalls` defaults off because a channel server that does not know those kinds refuses the whole `send_reply`. `showsToolResults: false` takes the calls without their answers: Telegram sends what a reply said before a call as its own message when the call arrives (user's decision, 2026-12-11). An `attachOnly` channel never mints the primary target.
- **Dual-role** servers' channel tools are hidden from the model, and dialling one as a tool server does not route its channel: `agentDefaults` alone does. A Sugary label runs on the agent's own model (user's decision, 2026-12-04).

## Approvals and alerts

- An approval's `Screen` carries codes, never prose; a channel skips an unknown one.
- **An approval or alert is offered on the deployment's channels and its household's own only**, never another household's server of the same name; whoever sees all is never offered another person's question.
- `ask_question` is asked of the anchor alone and only where it is advertised; the channel answers a `QuestionAnswer` as JSON, `answer: null` for nobody. How long it waits is the channel's own (the chat client's waits for its person; `chat-hub.md`). A turn spoken to a satellite (its principal's channel is attach-only) asks nobody, wherever it anchors (user's decision, 2026-12-14); an answer is taken only while its asker's standing reads Active. The question ends with its call: an agent that dies closes the socket, which is the tool's token (`QuestionOfADeadAgentTests`).
- An agent of a group an attach-only channel opened is built without `ask` (`asksItsPerson`, kept for the group's life and across a stale rebuild); the relay's refusal of a satellite turn stays for a satellite turn joining another channel's group.
- **The anchor is authoritative**: its answer, refusal and time-out settle every offer. Only an anchor that can show the question to nobody answers `NoAnswer` (ADR 0035).

## Turns

- **A person's turn carries the accounts service's assertion, and the agent believes only that** (`person-assertions.md`), verified in `ConversationGroup.AdmitAsync` before queueing. `Principal.UserId` is a label; nothing decides by it.
- **A suspended household starts nothing**: standing is asked for every message (`HouseholdStanding`), never at build, since a group outlives its turns. A household unreadable just now is refused (`StandingUnreadable`), never let through and never called suspended.
- `ConfigPatch` is honoured only for `patchableModels`. `ResponseFormat` is read off the turn's own user message only, so a worker never inherits it (ADR 0044).
- **`AppTurn` is a built app's ask** (`apps.md`, "App asks"):
  - Believed only from the deployment's `apps` URL endpoint (`AppTurns.IsAppsEndpoint`), never a household's server of that name nor a fire; that channel starts nothing else. Admitted on a person's `apps` assertion or a check's token, never both.
  - No topic, workers or memory; only the servers the ask declares.
  - **Nobody is asked about its calls**: a call that would be asked is refused as its tool result (three refusing rounds at most).
  - **An ask leaves nothing a later turn acts on** (user's decision, 2026-11-26): a `StartsLaterTurns` call (a delegated write, `web_login`, `web_handoff`) is refused whatever the whitelist says, and `McpFileSystemBackend` refuses such a write however it arrives. `run_now` is not refused.
  - A check's ask writes nowhere (mocked writes ride `Data` chunks).
