# nabu-satellite

Static aarch64-musl Wyoming voice satellite for Raspberry Pi, running the "ok nabu" wake pipeline in-process.

- **Standalone**, outside the .NET solution. `cargo test --release` must pass with no .NET built, no hub and no audio or USB device.
- **Same pinned toolchain** as the other crates (`rust-toolchain.toml`); never bump one alone.
- Release builds only via `scripts/build-release.sh`, never bare `cargo zigbuild`.

## Invariants

- **The satellite is the Wyoming server; the hub dials in.** A new connection supersedes the old one, or a dead peer holds the exclusive mic for the ~15-min TCP timeout.
- **Hub/mic reads and playback writes are not `select!`-safe**: they stay in pump tasks; `select!` races only `recv()`.
- **The playback pump is the device's only owner**, cues included (else EBUSY). Drain completions: unbounded channel (bounded deadlocks), with a generation so a stale one cannot blank a newer stream.
- **The sink is fixed 22 050 Hz mono S16LE**, whatever is announced: hub TTS, chime and cue WAVs must match.
- Device overrides keep the latency flags on **both** `--snd-command` and `--alert-snd-command`.
- A wake flushes only the detection gap of the pre-roll, never the wake word.
- Event `data` goes once, as the `data_length` body; a codec test pins it.

## Wire protocol

`PROTOCOL_VERSION` (`src/wyoming/event.rs`) moves with `WyomingWriter.ProtocolVersion`.

- `wake_rms` uses the hub SilenceGate's i16 units. A button sends no `wake_rms`; the hub marks a connection pause-capable only after a non-null one.
- **`room_rms` is absent, never null or zero**, until a full idle window has passed since the last trigger; zero would pin the hub's floor at silence. Measured before ducking. (The hub's own estimate read 6x the room on prod and cut people off.)
- `voice-stopped` and `listening-started` only move the LED; only `transcript` closes the capture.
- `alert` defaults to `false`. An alert sink that cannot open falls back to the normal sink. **Keep the 50 ms `try_wait` probe**: an undefined `pcm.alert` spawns fine then dies, which without it drops the connection for the whole alarm.

## LED (XVF3800, USB 2886:001a)

- Mid-turn drains return the ring to the turn's phase, so a segmented answer's seams read as Thinking.
- The 120 s Thinking fallback mirrors the hub's reply timeout.
- Dark without the udev rule + `plugdev` (`README.md`). Powers on lit, so `main.rs` blanks it at start and on exit signals.
