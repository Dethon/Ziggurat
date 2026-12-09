# Speech belongs to the household

Status: implemented, not deployed

Whisper and Kokoro are the heavy part of the deployment, and today every household's dictation,
voice mode and voice notes run on the operator's one Lemonade. They move to the household: a
household that wants speech hosts it in its tenant kit, and the deployment is no longer sized for it.

## Decisions (user, 2026-12-09)

- **WebChat dictation, WebChat voice mode and Telegram voice notes go through the household's own
  voice server.** Satellites already do.
- **No fallback.** A household with no voice server, or one that is offline, has no dictation, voice
  mode or voice-note transcription. The clients say so rather than offer a dead control.
- **The household's Lemonade is a service in the tenant kit**, called by the kit's voice server on
  the kit's network.
- **The deployment keeps a Lemonade for memory embeddings only** (every household needs recall, and
  it is light; ADR 0019).

## Shape

| Piece | Where | What |
|---|---|---|
| Speech routes | `McpChannelVoice/Services/SpeechEndpoint`, `HouseholdSpeechProtocol` | `GET /api/voice/speech` (is there speech), `POST …/transcribe` (a recording in, words and whisper's own doubt out), `POST …/speak` (text in, 22 050 Hz mono s16le streamed out). Only the relay may ask, by the tunnel's credential; not behind the announce API's switch. The server's own `IAudioTranscriber` and `ITextToSpeech`, so the model and the count are the satellites'. |
| Reach | `RelayedCalls._reaches` | `mcp-channel-signalr` and `mcp-channel-telegram` may reach `voice:/api/voice/speech` and nothing else of the voice server. |
| Client | `Infrastructure/Clients/Voice/HouseholdSpeechClient` | `IAudioTranscriber`, `ITextToSpeech` and `IHouseholdSpeech` over the relay, the household named per request (`TranscriptionRequest.TenantId`, `SynthesisOptions.TenantId`). No voice server to ask (the relay's 502/504/403, a 404 from an older voice server, no household) is `HouseholdSpeechUnavailableException`; anything else is speech that failed. Its own HTTP client, with no overall timeout. |
| Chat hub | `McpChannelSignalR` | Dictation and voice mode use that client; the endpointing gate stays in the hub. `VoiceHub:BaseUrl` names the relay; no channel names a model or a Lemonade. A household without speech is answered 503 with `HouseholdSpeechUnavailableException.ForPeople`. |
| Availability | `ChatHub.HasSpeech` → `ComposerState.Speech` | Asked as the first load ends and whenever the page is live again; the hub keeps a household's answer 30 s. Without speech the composer's control is Send and voice mode is not offered. |
| Telegram | `McpChannelTelegram` | Voice notes read by the sender's household's voice server; without one the note is answered with why. |
| Kit Lemonade | `TenantKit/docker-compose.yml`, service `speech` | The deployment's Lemonade image, serving whisper and Kokoro alone (`EMBEDDING_MODEL: ""`), on the kit's network with the render node; published on `LAN_BIND_ADDRESS:13305` for the speech typist. |
| Back-call | tunnel | The `lemonade` back-call tag, its targets and `backCalls.lemonadeUrl` are gone. |
| Deployment Lemonade | `DockerCompose/docker-compose.yml` | Embeddings only (`STT_MODEL: ""`, `TTS_MODEL: ""`), not published. |

## Usage

Speech is counted by the voice server that did it, on its metrics feed, where the relay stamps the
household. A spoken reply's channel (web, telegram, satellite) rides the request; a transcription's
count carries none, as before.

## Known limits

- A page that stays open and live while its household's voice server starts keeps its controls
  hidden until it is next live again or loaded: the hub pushes nothing about speech.
- The smoke kit runs one `speech` for both of its households.
- `HasSpeech` is one of a connection's hub calls, which the hub answers one at a time: behind a
  tunnel that is open and not answering it holds the connection's next calls for up to five seconds.
  A voice server that is not connected is answered at once.
- `speech-typist/src/config/file.rs` still describes the model name by the deployment's old compose
  anchor; the name it must match is now the kit's `STT_MODEL`.

## Migration (ai370), by hand at deploy time

Both projects must be updated together: the new deployment's Lemonade loads no whisper, and the old
kit's voice server would ask it for one over a back-call the new relay refuses.

`update.sh` was not read for this change: check it for services or `-f` files it names before
running it, and that the kit's `.env` and the three folders are in place first.

1. `docker compose stop lemonade` in the deployment's folder. The deployment's Lemonade must be
   recreated without its published port before the kit's `speech` starts, or 13305 is taken.
2. Copy `DockerCompose/volumes/lemonade-{hf-cache,recipe,llama}` to the kit's `volumes/` keeping
   ownership (`cp -a`; the image runs as UID 10001), so whisper and Kokoro are not downloaded again.
   The deployment keeps its own copy for the embedding model. A kit starting from nothing creates
   the three folders owned by 10001 first.
3. Kit `.env`: `STT_MODEL` as the deployment's was (the fine-tune's `STT_MODEL_CHECKPOINT` and any
   `STT_*` knob with it), `STT_BACKEND`, `RENDER_GID`, `LAN_BIND_ADDRESS`. Drop `STT_*`,
   `LAN_BIND_ADDRESS` from the deployment's `.env`.
4. `update.sh` (both projects). `speech` takes port 13305 on the LAN address the deployment's
   Lemonade held, so the speech typists' configuration does not change.

## Out of scope

Embeddings; a household's chat box (`lemonade-forwarder`); the speech typist's own configuration.
