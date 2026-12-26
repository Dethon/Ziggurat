---
paths:
  - "McpChannelSignalR/Services/StreamService*.cs"
  - "McpChannelSignalR/Hubs/ChatHub.Queue.cs"
  - "McpChannelSignalR/Hubs/ChatHub.Send.cs"
  - "Domain/Monitor/ConversationGroup*.cs"
  - "Domain/Monitor/ReplyDispatcher.cs"
  - "Domain/Agents/TurnSteering*"
  - "Infrastructure/Agents/McpAgent.cs"
  - "Infrastructure/Agents/TurnOptions.cs"
  - "Infrastructure/Agents/ChatClients/ToolApprovalChatClient.cs"
  - "WebChat.Client/State/Queue/**"
  - "WebChat.Client/State/Composer/**"
---

# Chat queue, stop and steering

Hub, page and agent share these contracts; every wire field added here stays optional both ways. The queue is in hub memory per topic.

- **A turn ends once, on the reply that says `IsComplete`**, never on its kind: a refused or failed turn is `Error` then `StreamComplete` under one key.
- A queued message passes every admission a send does; refused, it gives its place up and never ends the running turn.
- `OnQueueChanged` pushes may cross: the page keeps the later `Revision`.
- **Withdrawal** is its sender's alone, in the locked step a turn's end takes the head in: it wins or is `AlreadySent`, never both.
- **The composer always sends**; a queued message is drawn when the hub writes it. Its config patch is dropped: words go out on whatever the picker shows (user's decision).

## Stop

- **Stop returns the queue**: one locked step hands every queued and unstarted message back to its sender's composer for that topic, before the agent is told to cancel. Unsharing hands members' waiting words back too (user's decision, 2026-11-16).
- **One order to the agent** (`InAgentOrderAsync`, across topics): a stop's cancel, a queued start and a send's emit never interleave; the agent's `_drawnBefore` rests on it.
- A cancel names every turn key it handed back (`ReturnedTurnKeys`, and again in the `ReplyReceipt`), and the agent keeps nothing for them. **A message the hub drew always survives a stop.**

## Steering

- A steer goes only into a running turn acting for the caller's own person: their own, or a fire acting for them (user's decision, 2026-12-09). **The agent is the authority**, by verified account.
- **Only a heard steer is drawn**: drawn unheard, the agent waits for a message that never comes.
- **Steers waiting at a turn's end go in together** (user's decision, 2026-11-17): one turn under the first key, every other key ended by its own `StreamComplete`.
- The handle rides `ChatOptions.AdditionalProperties`, never ambient, so a worker is never cut. Concurrent tool invocation stays on (sequential leaves calls without results).
