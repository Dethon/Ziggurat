# Speech belongs to the household

Status: in-progress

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
| Speech routes | `McpChannelVoice`, `POST /api/voice/speech/transcribe`, `POST /api/voice/speech/speak` | A recording in, words and whisper's own doubt out; text in, 22 050 Hz mono s16le streamed out. Behind `VoiceHubAuth` (the relay's tunnel credential). The server's own `IAudioTranscriber` and `ITextToSpeech`, so metering and the model are the satellites'. |
| Reach | `RelayedCalls._reaches` | `mcp-channel-signalr` and `mcp-channel-telegram` may reach `voice:/api/voice/speech`, naming the household from the ticket / the chat's household. Nothing else of the voice hub. |
| Clients | `Infrastructure/Clients/Voice` | `HouseholdSpeechTranscriber : IAudioTranscriber` and a household-keyed speech client, over the relay (`VoiceHubHttp`). A gateway status is `VoiceHubUnavailableException`: the household has no speech just now. |
| Chat hub | `McpChannelSignalR` | Dictation and voice mode use those clients; the endpointing gate stays in the hub. `Dictation:Transcription:BaseUrl` and `VoiceMode:Speech` go; one `VoiceHub:BaseUrl` (the agent's relay) comes. |
| Availability | hub → page | The page learns whether its household has speech (a relayed probe of the voice server, cached briefly) and hides the microphone and the voice button when it has none. |
| Telegram | `McpChannelTelegram` | Voice notes transcribed by the chat's household's voice server; without one the note is answered with why. |
| Kit Lemonade | `TenantKit/docker-compose.yml` | A `lemonade` service on the kit's network with the GPU and the model caches; the voice server's `Stt`/`Tts` base URLs name it. Published on the LAN for the speech typist. |
| Back-call | tunnel | The `lemonade` back-call tag, its targets and `backCalls.lemonadeUrl` are removed: nothing of a household's speech reaches the deployment. |
| Deployment Lemonade | `DockerCompose/docker-compose.yml` | Embeddings only: no STT model, no speech pre-pull, not published on the LAN. |

## Usage

Speech is counted by the voice server that did it, on its metrics feed, where the relay stamps the
household. The channel (web, telegram, satellite) rides the request so the totals keep their split.

## Migration (ai370)

The home's kit gains the Lemonade container and its three cache volumes, moved from the
deployment's folder; the deployment's Lemonade stays for embeddings. Done by hand at deploy time,
with the user: nothing here moves a volume.

## Out of scope

Embeddings; a household's chat box (`lemonade-forwarder`); the speech typist's own configuration.
