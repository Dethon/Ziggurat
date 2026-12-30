---
paths:
  - "McpChannelVoice/**"
  - "satellite/src/**"
  - "scripts/enroll-voice.sh"
---

# Voice

Read `satellite/CLAUDE.md` before touching either side of the wire. All hub audio must be 22 050 Hz mono, the satellite's fixed sink.

- A profile folder is named by account user id; the hub reads profiles at start (rename = restart it), the extractor whenever they change.
- **Anything doubtful is the voice guest** (weak match, unknown folder, accounts outage), never the satellite's `Identity`: operators name satellites after people.
- **Voice keeps no topics; the agent mints them** (`POST /internal/topics`) for whoever the assertion names, never the body. The route rests on the signature and on Caddy never reaching `/internal`.
- **A wake has the agent's prompt read ahead** (`POST /internal/primed-prompts`), before anyone knows who speaks: whatever one speaker's or one conversation's enters a voice-served prompt or its tools makes the prime, and every other speaker's turn, miss the provider's cache. Each message names its sender instead.
- **The image ships no satellite and no locality**: they live in the kit's `TenantKit/satellites.env` and `VOICE_LOCALITY`, never `appsettings.json`, which every household's voice would dial.

## Approvals and alerts

- **One deliberate asymmetry**: a sure yes from Jev over a word-list refusal re-asks; a sure no over a word-list yes declines. The word list alone decides when the judge fails.
- **A spoken approval is its asker's**: a voice conclusively another enrolled person's is never taken. A question no satellite could put, or whose answer was lost, is `no_answer`, not `rejected`.
- **What a turn said before a call is spoken as the reply's `ToolCall` arrives, once a turn, and that call's question waits for it**; an alarm cuts both (user's decision, 2026-12-27).
- **The wording is measured**: change a question or the spoken prompt only with `ApprovalReaderJevTests` (armed eval) green. The reader gets the question alone.
- Only `PlaybackKind.Alarm` marks `alert: true`, derived by the playback queue; `AnnouncePriority.High` is deliberately not the marker (approval prompts share it).
- **A local mute must never swallow a timer**: re-send `alert-hold` every ring round; `alert-release` only when this satellite's overlapping alerts reach zero.

## Speech

- **Whisper and Kokoro are the kit's `lemonade-speech`**, for satellites, WebChat and Telegram alike; the deployment's Lemonade embeds only. A channel never names a model. `STT_MODEL` must agree between the container's pre-pull and the hub's request.
- **Kokoro pronounces by the voice's language** and detects nothing (`LanguageVoiceTextToSpeech`). A language added needs its `LinguaModel` in the csproj. `VoiceLanguageConfidence` (0.75, user's decision 2026-12-10) moves only with `LinguaLanguageDetectorTests` green.
- Don't lower `Stt.Streaming.FirstSplitAfterMs` (4 s): split commands decoded as wrong verbs. One model tells speakers, in quiet and loud rooms alike (user's decision, 2026-12-30), on the capture less its trailing silence; its bars are measured on that (`SpeakerVerificationSettings`).
- The end-of-utterance noise floor is capped, never raised (an inflated one cuts users off).
- Every local command carries an explicit local marker: "sube el volumen" is Music Assistant's.
- **The connection unwind is split on purpose**: release the arbiter registration synchronously before the async drain, or a dead link can win a wake.
- A much louder wake taking over another satellite's conversation is deliberate (`WakeArbitrationRules.CanSteal`).
