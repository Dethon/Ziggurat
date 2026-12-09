---
paths:
  - "McpChannelSignalR/VoiceMode/**"
  - "WebChat.Client/State/VoiceMode/**"
  - "WebChat.Client/State/Effects/VoiceModeEffect.cs"
  - "WebChat.Client/wwwroot/voice-mode.js"
  - "Domain/Prompts/SpokenTurnNote.cs"
---

# WebChat voice mode

Spec: `.scratch/webchat-voice-mode/spec.md`.

- **The loop is the page's; the hub's two routes keep nothing between requests.** A spoken turn goes through the ordinary send (`SendMessage` marked spoken → `ChatHub.SendSpoken`), never a second path: queueing, vouching and a new conversation's creation are the typed turn's.
- **One endpointing gate**: the hub ends an utterance with the satellites' `SilenceGate`. No voice detection in JavaScript.
- **The voice rules ride as an unstored user-role note** ahead of a spoken turn's message (`SpokenTurnNote`), never in the instructions: those are the cached prefix, and a typed turn in the same conversation must stay a chat turn.
- **No audio enters the WASM heap** in either direction; JavaScript calls back only at decisions.
- **Nothing awaited between deciding to say a run and handing it to the bridge**: runs are played in the order the bridge receives them.
- No barge-in: frames are streamed only during a listen.
- A spoken approval is settled only on a word-list yes or no; anything else is left to the card.
- **Whisper and Kokoro are the household's voice server's** (`.scratch/household-speech/spec.md`), never the deployment's: the hub names the household from the ticket and no model. No voice server is 503 with `HouseholdSpeechUnavailableException.ForPeople`, never a failed reading; `ComposerState.Speech` defaults true so a hub not asked yet costs nobody a control.
- Both routes sit behind `forward_auth` and take a dictation ticket (`DeploymentConformanceTests.SessionCheck`).
