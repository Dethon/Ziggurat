---
paths:
  - "McpChannelVoice/**"
  - "satellite/src/**"
  - "scripts/enroll-voice.sh"
---

# Voice

Read `satellite/CLAUDE.md` before touching either side of the wire. The satellite's sink is fixed 22 050 Hz mono: all hub audio must be 22 050 Hz.

- A profile folder is named by account user id; profiles are read at start (rename = restart hub and TSE).
- **Anything doubtful is the voice guest** (weak match, unknown folder, accounts outage): user id the fixed `household`, never the satellite's `Identity` (operators name satellites after people).
- The turn carries the accounts service's assertion (the guest's asked per utterance); the agent signs the guest's calls as the guest with its household, never as nobody.
- **Voice keeps no topics; the agent mints them** (`POST /internal/topics`) for whoever the assertion names, never the body. Through a tunnel the tunnel names the household (a foreign assertion is 403). The route rests on the signature and on Caddy never reaching `/internal`.

- **One deliberate asymmetry**: a sure yes from Jev over a word-list refusal re-asks; a sure no over a word-list yes declines. The word list alone decides when the judge fails, and on the Lemonade chat host (`.claude/rules/mcp-hosting.md`).
- **A spoken approval is its asker's**: a voice conclusively another enrolled person's is never taken. A question no satellite could put is `no_answer`, not `rejected`, so the other channels' offers decide.
- **The wording is measured**: change a question or the spoken prompt only with `ApprovalReaderJevTests` (armed eval) green; numbers do not carry across prompt shapes. The exec screen's reason is spoken before the question, never inside it, since the reader gets the question alone.

- **Alert routing.** Only `PlaybackKind.Alarm` marks `alert: true` on `audio-start`, derived by the playback queue, never set by a producer. `AnnouncePriority.High` is deliberately not the marker (approval prompts share it).
- **A local mute must never swallow a timer**: re-send `alert-hold` every ring round (the satellite's hold dies with its connection) and send `alert-release` only when this satellite's count of overlapping alerts reaches zero.
- **Whisper and Kokoro are the kit's `lemonade-speech`** (Lemonade beside the voice server), for the satellites and, through `/api/voice/speech` behind the relay's credential alone, for WebChat and Telegram (`.scratch/household-speech/spec.md`); the deployment's Lemonade embeds only. A channel never names a model: `lemonade-speech` holds one and refuses another.
- **Kokoro pronounces by the voice's language** (the first letter of its name) and detects nothing: `LanguageVoiceTextToSpeech` moves a text surely in another language to `Tts.OpenAi.Voices`' voice for it, under every caller. A language added there needs its `LinguaModel` in `McpChannelVoice.csproj`. `VoiceLanguageConfidence` (0.75, user's decision 2026-12-10) is measured against the Spanish prompts (`LinguaLanguageDetectorTests`): move it only with those green.
- `STT_MODEL` must agree between the container's pre-pull and the hub's request. A fine-tune needs `STT_MODEL_CHECKPOINT` (HuggingFace/ModelScope only) and re-measured confidence thresholds.
- Don't lower `Stt.Streaming.FirstSplitAfterMs` (4 s): split commands decoded as wrong verbs. A speculative decode is taken only on the **same pause** (by identity) and when TSE would skip it; speaker verification always sees the full capture.
- The end-of-utterance noise floor is capped, never raised (an inflated one cuts users off).
- Local commands run after the gibberish gate, and every phrase carries an explicit local marker: "sube el volumen" is Music Assistant's.
- **The connection unwind is split on purpose**: release the arbiter registration synchronously before the async drain, or a dead link can win a wake and suppress a real command.
- `SilenceGateFactory` alone builds a gate. `PlaybackQueue` settles exactly one outcome per job and owns synthesis (ADR 0003).
- A much louder wake taking over another satellite's conversation is deliberate (`WakeArbitrationRules.CanSteal`).
- **The image ships no satellite and no locality**: they live in the kit's `TenantKit/satellites.env` and `VOICE_LOCALITY`, never `appsettings.json`, which every household's voice would dial.
