---
paths:
  - "satellite/deploy/**"
  - "satellite/scripts/**"
  - "satellite/.cargo/**"
  - "scripts/provision-satellite-rs.sh"
  - "scripts/wsl-satellite*.sh"
---

# Satellite hardware, build and deploy

Knobs and defaults: `scripts/provision-satellite-rs.sh`'s header. Builds: `scripts/build-release.sh`, never bare `cargo zigbuild`.

## The office unit: reSpeaker XVF3800 + MiniAmp

- **Firmware 2.0.10** fixed the capture-only-while-playing clock. Read it with `xvf_host VERSION` in `/opt/xvf3800-host/`; upgrade in place from `respeaker/reSpeaker_XVF3800_USB_4MIC_ARRAY` `xmos_firmwares/usb` with the service stopped: `sudo dfu-util -R -e -a 1 -D <fw>.bin` (alt 0 is the factory fallback). **Only the plain 2-channel build.**
- **AEC is a negative result** (2026-07-16, re-checked at 2.0.10): inert with the speaker on the external MiniAmp. Don't redo without an amp on the XVF3800's own jack or new firmware. The `PCM` mixer's −23/−20 dB is headroom: 0 dB hard-clips the reference.
- Don't redo: `snd_usb_audio index=0` pinning (probe fails -16) or a 48 kHz capture plug (capture is 16 kHz only).
- Its command is `satellite/README.md` → "Deploying the office unit": **never without `MUSIC_HUB`/`MUSIC_ROOM`** (it comes back voice-only) **or its calibrated `TTS_VOLUME`/`MASTER_VOLUME`**.
- Wake tuning: one knob at a time, judged on live false wakes; don't tighten `THRESHOLD`/`WAKE_WINDOW` globally (costs wakes under TV). `WAKE_MIN_RMS` 350 / `WAKE_QUIET_RMS` 200 are this mic's.
- qemu smoke tests need `--no-wake`. On WSL prefer `wsl-satellite-winaudio.sh`: WSLg's audio bridge degrades playback.
