---
paths:
  - "satellite/deploy/**"
  - "satellite/scripts/**"
  - "satellite/.cargo/**"
  - "scripts/provision-satellite-rs.sh"
  - "scripts/wsl-satellite*.sh"
---

# Satellite hardware, build & deploy

Knobs and defaults are documented in `scripts/provision-satellite-rs.sh`'s header; this keeps device facts and traps.

## Hardware: reSpeaker XVF3800 + MiniAmp (deployed office unit)

- **Firmware**: the unit runs **2.0.10**, which fixed ≤2.0.6's capture-only-while-playing clock (so no `nabu-micclock` feeder). Read it with `xvf_host VERSION` in `/opt/xvf3800-host/`; upgrade in place from `respeaker/reSpeaker_XVF3800_USB_4MIC_ARRAY` `xmos_firmwares/usb` with the service stopped: `sudo dfu-util -R -e -a 1 -D <fw>.bin` (alt 0 is the factory fallback). **Only the plain 2-channel build**: `_48k`/`6chl` break the 16 kHz/2ch contract.
- **AEC is a negative result** (2026-07-16, re-checked at 2.0.10): with the speaker on the external MiniAmp the XVF3800's echo cancellation stays inert (ERLE 0 dB at every delay). Don't redo without an amp on the XVF3800's own jack or new firmware. The Array's UAC `PCM` mixer ships at −23/−20 dB as headroom; 0 dB hard-clips the reference.
- Don't redo: `snd_usb_audio index=0` pinning (USB probe fails -16) or a 48 kHz capture plug (capture is 16 kHz only).

## Build & Deploy

- Release builds go through `scripts/build-release.sh`, **never bare `cargo zigbuild`** (fp16 shim, target-cpu pinning: `satellite/README.md`).
- The office unit's exact command is `satellite/README.md` → "Deploying the office unit"; **never provision it without `MUSIC_HUB`/`MUSIC_ROOM`** (it comes back voice-only), and **pass its calibrated `TTS_VOLUME`/`MASTER_VOLUME`**, or a re-provision resets it to factory levels.
- Wake tuning: change one knob at a time and judge on live false wakes (0.5 / window 2 woke on speech blips in prod, 2026-11-03). The quiet-room level is the louder of two medians because either window alone lost a real wake (2026-10-13); don't tighten `THRESHOLD`/`WAKE_WINDOW` globally instead (costs wakes under TV). `WAKE_MIN_RMS` 350 / `WAKE_QUIET_RMS` 200 are this mic's measurements; another mic needs its own.
- qemu smoke tests need `--no-wake`. On WSL prefer `wsl-satellite-winaudio.sh`: WSLg's RDP audio bridge degrades playback.
