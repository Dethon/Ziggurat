---
paths:
  - "satellite/src/music.rs"
  - "satellite/src/volume.rs"
---

# Satellite music ducking & local speaker volume

## Music ducking

- **Listening, Thinking and Speaking all duck; only Idle restores** (after `--music-restore-grace-ms`). Ducking through Thinking is deliberate: restoring on it brought the music up under a user waiting for the reply. Don't "fix" it back.
- Duck caps force-restore a state the hub never ends: Thinking's 120 s is the hub's `FollowUp.ReplyTimeoutMs`, the same deadline `led.rs` blanks on; keep the three in step. Speaking stays **uncapped**: a cap flapped the music up ~0.5 s before a long reply finished.

## Local speaker volume

- The hub's `speaker-volume` drives the **master** (PipeWire sink on music units, the provisioned `Nabu` ALSA softvol on voice-only ones), never the calibrated `Music`/`TTS`/`Alert` softvols. Passing both backend flags is rejected: the loser would leave the unit confirming at a level nobody hears.
- A step is the same dB on both backends, so one spoken command sounds the same everywhere; PipeWire's scale is cubic, so it reads, snaps to the grid and writes absolutely; never a blind relative `wpctl` bump.
- **An alarm must ring on a muted speaker.** `alert-hold` unmutes without clearing `user_muted` and is idempotent (the hub re-sends it every ring round and counts overlapping alerts, sending `alert-release` at zero). `user_muted` and the hold live together, process-scoped, under one gate.
- **A mute during a hold is deferred to the release**: "silencia el altavoz" said just before a timer fired once silenced the timer. An unmute lands at once. `HoldGuard` puts the user's mute back if the hub dies mid-alarm.
- The `mute` cue plays before the mute applies (on the pump's acknowledgement, also when the cue is dropped); the wait is a detached task, never the `select!` loop.
