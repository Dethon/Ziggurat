# WebChat voice mode

Status: implemented, not yet heard on a device

A hands-free way to drive the open WebChat topic that behaves like a satellite: tap, hear the awake
cue, speak, the server decides when you stopped, the reply is spoken sentence by sentence, a chime
opens a follow-up window, and silence ends the conversation with the done cue.

## Decisions (user, 2026-12-08)

- **A spoken turn lands in the open WebChat topic**, as the signed-in person, answered by the
  selected agent. The browser is not a satellite of the household voice server: that server dials
  out over unauthenticated TCP from inside the tenant kit and knows a room, not a person.
- **Tap, then hands-free.** No wake word in the browser.
- **A spoken turn is answered under the voice rules** (`Domain/Prompts/Sections/voice.md`); a typed
  turn in the same topic stays a chat turn.
- **Spoken besides replies:** tool approvals (question spoken, a spoken yes/no settles it, the card
  still works) and the awake, follow-up and done cues. Ringing alerts are not spoken.

## Shape

The loop is the client's; the hub offers two stateless routes beside dictation's, behind the same
proxy check and the same hub-minted ticket.

| Piece | Where | What |
|---|---|---|
| Endpointing | `Infrastructure/Voice/Endpointing` | `SilenceGate` and `AdaptiveLevelTracker`, moved out of the voice server so there is one endpointing mechanism. No VAD in JavaScript. |
| Speech client | `Infrastructure/Clients/Speech` | `OpenAiTextToSpeech` and its wrappers, moved out of the voice server; `AddLemonadeSpeech`. |
| Sentence runs | `Domain/Speech/SentenceSplitter` | Shared by the voice server and the WASM client. |
| Listen | `McpChannelSignalR`, `GET /api/voice-mode/listen` (WebSocket) | Browser sends 16 kHz mono s16le frames; hub runs the gate, then the shared transcriber. |
| Speak | `McpChannelSignalR`, `POST /api/voice-mode/speech` | Text in, streamed 22 050 Hz mono s16le out. |
| Spoken turn | `ChatHub.SendSpoken` → `ChannelMessageNotification.Spoken` | The person's message is marked spoken. |
| Voice rules | `Domain/Prompts/SpokenTurnNote` | While the turn in flight is a spoken one, the voice section goes as one unstored user-role note ahead of that turn's message. The instructions (the cached prefix) are untouched. |
| Loop | `WebChat.Client` `VoiceModeEffect`, `voice-mode.js` | Listening → Thinking → Speaking → follow-up, driven in C#, audio in the browser. |

### Listen wire

Client → hub: binary PCM frames. Hub → client, text frames, then the hub closes:

- `{"type":"speech-ended"}` when the gate ends the utterance (the indicator turns to Thinking).
- `{"type":"transcript","text":"…"}`
- `{"type":"no-speech"}` for a window nobody spoke into, or words whisper could not read.
- `{"type":"error","text":"…"}`

### Loop

1. Tap: microphone and audio context open inside the gesture; awake cue; listen.
2. No speech: done cue, voice mode off.
3. Transcript: sent with `SendSpoken` through the ordinary send path (queue, vouching, new-topic
   creation all as typed). Indicator Thinking.
4. Reply text is split into sentence runs as it streams (first run ≥ 40 chars, later ≥ 140) and each
   run is fetched and played in order. Reasoning is never spoken.
5. Reply complete and playback drained: follow-up chime, echo tail, listen again, up to `MaxTurns`.
6. An approval asked during a spoken turn is spoken (`¿Apruebas …? Di sí o no.`), listened for
   twice, and settled through the hub call the card uses. No answer leaves the card pending. The
   answer is read in the page by the satellites' word list (`Domain/Speech/ApprovalGrammarParser`)
   alone: their judge (`JudgedApprovalReader`) bills the turn that asked, which a page cannot name.
   "Adelante" or "hazlo" is therefore asked again and then left to the card.
7. No barge-in: the microphone is not streamed while thinking or speaking. Tapping the button again,
   leaving the topic or a listen that loses its connection ends voice mode at once. A hub
   connection lost while a reply is awaited does not: the reply is resumed as any is, and said. It does not start while a
   reply is being written in the topic.

## Configuration

`McpChannelSignalR/appsettings.json` `VoiceMode`: `Endpointing`, `FollowUp`, `Speech`. The
endpointing values are the hub's own (a phone's microphone is not an XVF3800); nothing here has to
agree with the household voice server.

## Out of scope

Wake word; barge-in; speaker verification (the person is the signed-in one); spoken alerts and
timers; local volume commands.

## Not verified by the free suite

Whether a model obeys the voice rules when they arrive as a note rather than as instructions is an
eval question (`VoiceScenarios`); the free suite proves only that the note is sent.

`voice-mode.js` (capture, the cues, streamed playback, the resampler) has run only in Chromium with
a fake microphone. Echo cancellation against the reply's tail, the screen wake lock and playback
on a phone are unheard.
