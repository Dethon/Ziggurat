---
paths:
  - "satellite/src/music.rs"
  - "satellite/src/volume.rs"
---

# Satellite music ducking and local volume

- **Listening, Thinking and Speaking all duck; only Idle restores.** Restoring on Thinking brought the music up under a user waiting for the reply: don't "fix" it back.
- Thinking's 120 s cap is the hub's `FollowUp.ReplyTimeoutMs`, and `led.rs` blanks on it too: keep the three in step. Speaking stays **uncapped**.
- `speaker-volume` drives the **master**, never the calibrated `Music`/`TTS`/`Alert` softvols. A step is the same dB on both backends: PipeWire's scale is cubic, so write absolutely, never a blind relative `wpctl` bump.
- **An alarm must ring on a muted speaker**: `alert-hold` unmutes without clearing `user_muted` and is idempotent. **A mute during a hold is deferred to the release**; an unmute lands at once.
- The `mute` cue plays before the mute applies; that wait is a detached task, never the `select!` loop.
