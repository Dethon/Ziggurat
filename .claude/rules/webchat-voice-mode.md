---
paths:
  - "McpChannelSignalR/VoiceMode/**"
  - "WebChat.Client/State/VoiceMode/**"
  - "WebChat.Client/State/Effects/VoiceModeEffect.cs"
  - "WebChat.Client/wwwroot/voice-mode.js"
  - "Domain/Prompts/SpokenTurnNote.cs"
---

# WebChat voice mode

- **The loop is the page's; the hub's two routes keep nothing between requests.** A spoken turn goes through the ordinary send (`TurnSender`), never a second path, and that send's answer alone says what became of it.
- **One endpointing gate**: the satellites' `SilenceGate`, in the hub. No voice detection in JavaScript, and no audio in the WASM heap.
- **The voice rules ride as an unstored user-role note** ahead of a spoken turn's message (`SpokenTurnNote`), never in the instructions: those are the cached prefix, and a typed turn must stay a chat turn.
- **What belongs to the open conversation alone ends on `OpenConversation.Left`**, never on the actions that leave it. **What follows a reply hears `ReplyGrew`**: `StreamChunk` is the live buffer, and stops once the page has the message.
- **Nothing awaited between deciding to say a run and handing it to the bridge**: runs are played in the order the bridge receives them.
- **The microphone is open only while somebody is listened to**, so there is no barge-in: an open one puts an Android phone in a call, and the reply is then heard at a call's volume or at the ear. Chrome for Android does not let a page choose the output instead (`setSinkId` was tried and reverted, 2026-12-09).
- A spoken approval is settled only on a word-list yes or no; anything else is left to the card.
- Speech is the household's voice server's, never the deployment's; none is 503. `ComposerState.Speech` defaults true so a hub not asked yet costs nobody a control.
- **The reply being said is over at its turn's end (`TurnEnded`)**, whatever follows on the stream; a service's words and end beside it are not its. A person's message names its send (`CorrelationId`), a service's prompt never does: one's own typed next is said too. A stream taken up again tells every turn in its state once more: which one is awaited is known by its name, never by its words or its order.
