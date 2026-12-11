---
paths:
  - "McpChannelSignalR/**"
  - "Domain/DTOs/WebChat/**"
  - "Domain/Conversations/**"
  - "Infrastructure/StateManagers/RedisThreadStateStore*.cs"
  - "Infrastructure/StateManagers/ChatHistoryProjection.cs"
  - "Infrastructure/StateManagers/TopicRecordScripts.cs"
  - "Infrastructure/Agents/ChatClients/RedisChatMessageStore.cs"
  - "Infrastructure/Clients/Push/**"
  - "Infrastructure/StateManagers/RedisPushSubscriptionStore.cs"
  - "WebChat.Client/wwwroot/push-handler.js"
  - "WebChat.Client/State/Topics/**"
  - "WebChat.Client/State/Space/**"
  - "WebChat.Client/Components/SpaceSwitcher.razor"
  - "WebChat.Client/State/Streaming/**"
  - "WebChat.Client/Services/Streaming/**"
---

# Chat hub

- **Identity comes from the proxy, never the browser.** Caddy `forward_auth` overwrites the `ForwardedAccount` headers; the hub trusts only the signed `X-Ziggurat-Assertion` (channel `signalr`). A host with no proxy refuses every connection. A connection outlives its assertion, so every send path asks a fresh assertion for the connection's **session** (never the account id) as the turn is sent; a revoked session refuses the turn, a running turn finishes. Ended sessions abort held connections via `SessionsEnded` (unreachable accounts closes nothing).
- **A connection joins its household's group before the hub asks the accounts service anything**, and one whose session no longer says what its assertion did is sent `OnAccessChanged` as it opens: a change is then either announced to it or seen at connect, never neither. An unreadable session decides nothing.
- `Sender`/`OwnerName` are labels, never keys: anything that finds a person reads the account (`Principal.Account`, `ChatMessage.GetAuthorId()`).
- **`TopicViewer` is the one visibility rule**, applied identically by hub, store and client. Seeing all (`sees-all`) is reading, never deciding. Filters (`TopicFilter`) only narrow `Sees`. Old `GetTopicPage`/`SearchTopics` stay for installed clients.
- **Every topic key names its household**; the household is always the connection's `ForwardedAccount.TenantId`, never a client's word. The one household-free key (`topic-of:`) means its caller must apply `TopicViewer` before save/delete.
- **Every hub call naming a topic, session or approval resolves the stored topic first** and refuses an unseen one with exactly "No such conversation." (same words as nonexistent; `TopicRefusals.NoSuchConversation`, shared with the client, which closes the topic on it). A conversation no topic holds is read by nobody (Telegram ids are guessable). A topic saved from the client is always the connection's person's and private.
- **Approvals** are settled only by the asker's account (topic owner if acting for nobody); others get false and it stays pending.
- **Push** for a private topic goes only to its owner. Each subscription carries the subscribing session (hub-stamped); a stale one is removed only if unchanged since read (`RemoveUnchangedAsync`), and every store change to a phone is one transaction — a non-atomic version lost subscriptions.
- Failed turns are kept for retry but never read by the model or memory extraction. Service-started turns render as a line (`ServiceNotice`).
- **A conversation's model and effort are its topic's** (`TopicMetadata.ConfigPatch`; user's decision, 2026-12-11): set by `SetTopicConfig` for whoever may continue it, by its own script beside the stamps. Pages still send the pick with each turn; the agent reads only the turn's. A new topic is begun on the device's last pick, a fork on its source's.
- Read position is per person (`TopicMetadata.ReadBy`); a member reading a shared topic clears nothing for others (user's decision, 2026-11-05).
- Review copies: ownership comes from the turn's `Principal`; the asking channel never names where the copy goes or whose it is (ADR 0046). A group's copy is shared and nobody's.
- **Rewrites** (`.scratch/chat-edits/spec.md`) are Domain's (`HistoryRewrite`), applied in one transaction that refuses when the line moved past the page's last entry id or a turn is in flight, or on a topic another channel mirrors. Legacy entry ids are computed, never stored. A failed turn is never a version.
- Tool-call layout is render-only: stored messages stay one per provider message. Live and reloaded steps share `ToolSteps` so a reload draws what streamed. Tool images are referenced by a function of conversation + call id alone, so nothing extra is stored on the line.
- **A worker's run is its conversation's** (`WorkerRunKey`, found through `agent-runs:`): whatever writes, rewrites, deletes, clears or forks a conversation's line keeps, removes or copies its runs with it. Two calls continuing one run at once each append a whole part; neither sees the other's. A worker's steps reach a page only as `ToolCallStep.Steps` under the existing tool-call kinds (a new reply kind would be refused whole by an older channel server), folded by `WorkerStep.At` so a step handed twice lands on itself, and never enter the parent's history (`WorkerActivityContent` is not collected: the model would read a worker's calls as its own).
- A stopped reply is kept only while the line still ends where the turn read it (a delete that stopped it is never undone). `Transcript.StartsPersonsTurn` is the one turn-boundary rule; continuations are read by the model but never shown, counted or remembered.
- **A lost wire is not a reply ending or failing**: a transport fault while a hub stream is read is `HubStreamLostException`, never drawn; the reply stays in flight on the page (`TopicStreams`, waiting for its wire) until a resume claims it, and that resume draws it over the history read again, in one step.
- A joining page gets the stream's backlog under the same lock as its subscription (`StreamService.Join`). A page that may no longer see a topic stops reading; it never stops a reply not its own.
- **Spaces** are the household config's `spaces` section; the WebChat host keeps no list. App spaces never appear in `GetSpaces` (byte-for-byte stable for old clients) and are "No such space." to `JoinSpace`. `GetSpacesAndApps` failing to reach the apps server costs only the apps, never a `HubException`. The client asks for the switcher list last in its first load (the hub serializes a connection's invocations). Removed spaces' topics are listed in the default space, read-side only — nothing is moved.
