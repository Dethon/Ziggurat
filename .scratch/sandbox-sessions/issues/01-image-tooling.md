# 01 — The image carries what agents kept installing

Status: implemented, awaiting deploy

A command is unprivileged, so nothing apt installs can be added by one, and what pip installs lands
in the home once per venv. A sandbox home in use showed the pattern (2026-12-05): several PDF readers
and OCR engines, the usual numeric and scraping packages, a speech-to-text venv and a second ffmpeg —
the image already had ffmpeg and the skill did not say so.

## Done when

- The image ships the document, OCR, image, archive and build tools, and a pinned Python set
  (`McpServerSandbox/python-requirements.txt`), for amd64 and arm64.
- `SandboxToolingE2ETests` holds each as the command's user finds it.
- The `sandbox` skill names what is there, ffmpeg included.

## Left out on purpose

- **torch and GPU stacks**: several GB and per-architecture; `faster-whisper` covers speech without it.
- **LaTeX**: a PDF is written through `soffice`.
- **A baked Whisper model**: fetched into the home on first use. The sandbox's network cannot reach
  the deployment's Lemonade.

## Cost

The image grows from 2.18 GB to about 5.5 GB (amd64, which the deployment is). The arm64 image was
not built; every pinned wheel was resolved for `aarch64` with `pip download`.

## Comments

2026-12-05: implemented on branch `sandbox-image-tooling`. The reworded skill was not put through
the eval. A real transcription (`faster_whisper`, the `tiny` model fetched into the home, 5.6 s) was
run by hand as the command's user; the suite only decodes, since a model needs the network.

Two defects the hand checks found, both now held by `SandboxToolingE2ETests`: `av` 19 broke every
decode while the import passed (pinned to 18), and LibreOffice conversions started together failed
on the shared profile (the image's `soffice` gives each run its own).
