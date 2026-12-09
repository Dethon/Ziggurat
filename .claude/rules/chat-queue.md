---
paths:
  - "McpChannelSignalR/Services/**"
  - "McpChannelSignalR/Hubs/**"
  - "Domain/Monitor/ConversationGroup*.cs"
  - "Domain/Monitor/TurnRefusals.cs"
  - "Domain/Agents/TurnSteering*"
  - "Infrastructure/Agents/McpAgent.cs"
  - "Infrastructure/Agents/ChatClients/**"
  - "WebChat.Client/State/Queue/**"
  - "WebChat.Client/State/Composer/**"
---

# Chat queue, stop and steering

Hub, page and agent share these contracts; every wire field added here stays optional both ways. The queue is in hub memory per topic (a restart loses it).

## Queue

- **A turn ends once, on the reply that says `IsComplete`**, never on its kind: a refused or failed agent turn is `Error` (not complete) then `StreamComplete` under the same key.
- `EnqueueMessage` keeps its signature (installed pages bind it). A queued message passes every admission a send does; refused, it gives its place up and never ends a turn on the stream (that would end the running one).
- `OnQueueChanged` pushes may cross: the page keeps the later `Revision`.
- **Withdrawal is its sender's alone**, in the same locked step a turn's end takes the head in: it wins or is refused `AlreadySent`, never both.
- **The composer always sends**; a queued message is drawn when the hub writes it, by correlation id alone. A queued message's config patch is dropped: words go out on whatever the picker shows (user's call).

## Stop

- **Stop returns the queue**: one locked step moves every queued (and taken, unstarted) message to its sender before the agent is told to cancel; nothing starts after.
- **One order to the agent** (`StreamService.InAgentOrderAsync`, across topics): a stop's cancel, a queued start and a send's emit never interleave, and nothing follows a cancel but a new stream's; the agent's `_drawnBefore` rests on it.
- `TakeReturned`/`TakeUnshared` hand over and forget in one locked step. Returned words go only to that topic's composer, never whichever is on screen.
- Unsharing hands members their waiting words back (user's decision, 2026-11-16).

## Steering

- A steer goes only into a running turn acting for the caller's own person (`RunningQueue.RunningFor`): their own turn, or a fire acting for them — a login wake, their schedule's or watch's fire (user's decision, 2026-12-09). The hub offers a fire only where its announce opened the stream; its end, an agent-started turn's, is then the steered turn's end. One attached to a running stream is nobody's to steer and ends no steered turn. `ChannelMessageNotification.Steer` is inbound only. Every reply is under the steer's queued id as `TurnKey` (`HeldForSteer` relies on it).
- **Only a heard steer is drawn**: drawn unheard, the agent waits for a message that never comes.
- **Steers waiting at a turn's end go in together** (user's decision, 2026-11-17): one turn under the first key, every other key ended by its own `StreamComplete`, which the hub counts without drawing. No timer: a lost poll answer is redelivered (`channels.md`, "A batch is handed out until its poller says it arrived").
- **The agent is the authority**: it cuts a turn only if the steer's verified account is the one the turn acts for (its assertion's, or a fire's delegation's; never nobody's fire or the guest's). The handle rides `TurnRunOptions` → `ChatOptions.AdditionalProperties`, never ambient, so a worker is never cut. Concurrent tool invocation stays on (sequential leaves calls without results).

## Stop vs. steer

- **A stop's cancel names every turn key it handed back** (`ReturnedTurnKeys`), and the agent keeps nothing for them: their words live in the composer alone. The `IsComplete` reply's receipt carries them too (`ReplyReceipt`), and the agent starts a conversation's next turn only after its last `send_reply` returned.
- **A message the hub drew always survives a stop**, kept as stopped with no answer.
