---
paths:
  - "McpChannelSignalR/Hubs/**"
  - "McpChannelSignalR/Internal/**"
  - "McpChannelSignalR/Services/**"
  - "Domain/DTOs/WebChat/**"
  - "Domain/Conversations/**"
  - "Infrastructure/StateManagers/RedisThreadStateStore*.cs"
  - "Infrastructure/StateManagers/ChatHistoryProjection.cs"
  - "Infrastructure/StateManagers/TopicRecordScripts.cs"
  - "Infrastructure/StateManagers/RedisPushSubscriptionStore.cs"
  - "Infrastructure/Agents/ChatClients/RedisChatMessageStore.cs"
  - "Infrastructure/Clients/Push/**"
  - "WebChat.Client/wwwroot/push-handler.js"
  - "WebChat.Client/State/Topics/**"
  - "WebChat.Client/State/Space/**"
  - "WebChat.Client/State/Streaming/**"
  - "WebChat.Client/Services/Streaming/**"
---

# Chat hub

**Installed pages outlive a deploy**: old hub methods, DTO fields and `push-handler.js`'s `title`/`body`/`url` stay, and a new reply kind or field must be harmless to a page that does not know it. The hub leaves out a field that is null, so a nullable member of what it sends is never `required` nor defaults to anything but null.

## Who sees what

- **Identity comes from the proxy, never the browser**: the hub trusts only the signed `X-Ziggurat-Assertion`. A connection outlives its assertion, so every send asks a fresh one for the connection's **session**, never the account id.
- A connection joins its household's group **before** the hub asks accounts anything, or a change made as it opens is told to nobody.
- `Sender`/`OwnerName` are labels, never keys.
- **`TopicViewer` is the one visibility rule**, in hub, store and client. Seeing all is reading, never deciding.
- **Every topic key names its household**, always the connection's own. `topic-of:` alone does not: its caller applies `TopicViewer` before save or delete.
- **Every hub call naming a topic, session or approval resolves the stored topic first** and refuses an unseen one with `TopicRefusals.NoSuchConversation`, the same words as nonexistent. A conversation no topic holds is read by nobody (Telegram ids are guessable).
- **Approvals and questions are settled by the asker's account alone** (topic owner if acting for nobody). A question waits with no session, stream or page until answered, cancelled, stopped or its topic deleted (user's decision, 2026-12-14); its card is never in the stream's backlog. An approval's card comes on the stream, or by `OnApprovalAsked` where none runs; a page taking a topic up reads both registers.
- **Push** for a private topic goes only to its owner, and only the stale subscription as it was read is removed (`RemoveUnchangedAsync`): a non-atomic version lost phones.
- Read position is per person (user's decision, 2026-11-05), and only a page being looked at reads.
- **The ordinary list is in each person's own order, set by hand** (`TopicPlace`; user's decision, 2026-12-28): no write moves a row.
- **A side chat is a topic under its main chat (`SideOf`)**, in no list, archive or search and deleted with it (user's decision, 2026-12-29). Its news goes out as `OnSideChatChanged`: an installed page would list it.
- **A side chat's turn reads its main chat's messages, never a summary of them** (user's decision, 2026-12-29): the agent copies them into the side chat's line, marked inherited, a running turn's from its own memory (`TurnsUnderWay`), so both must run in one agent process. The hub says only whether the sender still sees the main chat (`ReadsMain`).
- **A page has two conversations on screen**: what asks whether one is being looked at asks `TopicsState.IsOnScreen`, and words, held sends and the microphone name the composer they are for.
- Review copies: ownership comes from the turn's `Principal`; the asking channel never names where the copy goes (ADR 0046).

## The line and the page

- **Every page follows a reply by the resume wire, its sender's included** (user's decision, 2026-12-27). A reply over before a page asked after it is read from the history, so whatever a stream tells must be kept before it is told; one over between its state and its wire is handed over for a minute (`RestOf`), only to a page that names the stream.
- **A stop alone ends a stream before its turn is kept**: the agent says when it is (`settle_stop`), and the hub tells the pages (`OnStopSettled`; user's decision, 2026-12-27). No page waits or asks again for it.
- **A turn asked for on a page is `TurnSender`'s from the press**: whoever asks waits for nothing first, so its order and its conversation are the press's.
- **A topic's streams are numbered, the later the greater, across restarts too**: a send's answer, a start's push and the state all name theirs, and the page asks after each once. A resume that saw another stream than the one running is ended at once.
- **A person's message keeps the id its page sent it under (`SentAs`), send to history**: a page finds its own by that alone, never by its words.
- **The history holds nothing of a turn still running**: a page's own copy, or an open conversation after an interruption, is replaced by a resume alone, in one step. Drawn by itself the history takes the question and the reply off the page. A lost wire (`HubStreamLostException`) is not a reply ending or failing.
- Live and reloaded steps share `ToolSteps`, so a reload draws what streamed. **Anything new a folded group draws must be in the outline** (`GetHistoryOutline`), and anything new said on a step must count in `ToolCallStep.Progress`, or no page draws it.
- What is said beside a reply (a worker's steps, a summary's mark) rides the existing tool-call kinds and is never collected into the history the model reads.
- Failed turns are kept for retry but never read by the model or memory. **A retry names the message it says again (`RetryOf`)** and takes its place; the same words alone never do, since another person may have said them. One that failed after it said or did something is kept as a stopped turn is, and its Retry is a Continue, so tools that ran never run twice. So is one the agent's process died in: the next agent keeps it from its journal (`ITurnJournal`) **before it dials any channel**, since the hub ends that reply on its first poll and the pages then read the history.
- **A turn refused before it ran is kept as a failed one before it is told**, on every channel, so a page that follows too late finds it in the history (user's decision, 2026-12-27); a queued message refused as its turn starts too, its sender admitted as it was queued. Not where the sender was not verified, is disabled or named another household's conversation; never a fire's or an app's ask.
- **Whatever writes, rewrites, deletes, clears or forks a conversation does the same to its workers' runs** (`WorkerRunKey`), each with its summary, and to its usage count.
- **Rewrites** are Domain's (`HistoryRewrite`), in one transaction that refuses when the line moved past the page's last entry, a turn is in flight, or another channel mirrors the topic. A failed turn is never a version. A slot may sit inside a reply (`PutAsideAfterCall`): pages are told of it as `VersionsWithin`, beside the reply's own `Versions`.
- **Stop answers no approval or question for anybody**; the agent's cancel ends their calls. `Transcript.StartsPersonsTurn` is the one turn-boundary rule, `Continuation` the one rule for what can be carried on; a Continue's ask is never shown, counted or remembered.
- A conversation's model and effort are its topic's (user's decision, 2026-12-11); the agent reads only the pick each turn carries.

## Spaces

The household config's `spaces` section; the WebChat host keeps no list. App spaces never appear in `GetSpaces` (spelled out in a test, for old clients) and are "No such space." to `JoinSpace`. A removed space's topics are listed in the default one, read-side only: nothing is moved.
