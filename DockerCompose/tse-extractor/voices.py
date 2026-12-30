"""The household's enrolled voices: /voices/<account id>/enroll-*.wav, what scripts/enroll-voice.sh writes. Any other
.wav in there (a capture kept to be listened to, half an upload) is nobody's enrolment."""
import logging
import threading
from pathlib import Path

import numpy as np
import soundfile as sf

RATE = 16000
SHORTEST = RATE // 4  # the spectra mirror the ends of what they are given, and need ends to mirror
log = logging.getLogger(__name__)


def read(source):
    audio, rate = sf.read(source, dtype="float32", always_2d=True)
    if rate != RATE or len(audio) < SHORTEST:
        raise ValueError(f"{len(audio)} samples at {rate} Hz: at least {SHORTEST} at {RATE} are asked for")
    return audio.mean(1)


class Enrolled:
    """Read again whenever the folder has changed, and only then: every request looks."""

    def __init__(self, directory, models):
        self._directory, self._models = Path(directory), models
        self._lock = threading.Lock()
        self._read = {}  # speaker -> (its files as they stood, what the separator is told or None)

    def voices(self):
        """{speaker: what the separator is told of them}"""
        with self._lock:
            files = {}
            for take in sorted(self._directory.glob("*/enroll-*.wav")):
                stat = take.stat()
                files.setdefault(take.parent.name, []).append((take, stat.st_size, stat.st_mtime_ns))
            self._read = {
                speaker: self._read[speaker] if self._read.get(speaker, (None,))[0] == takes
                else (takes, self._target(speaker, [take for take, _, _ in takes]))
                for speaker, takes in files.items()}
            return {speaker: target for speaker, (_, target) in self._read.items() if target is not None}

    def _target(self, speaker, takes):
        try:
            return self._models.target(np.concatenate([read(str(take)) for take in takes]))
        except Exception:
            # One person's broken recording is no reason to stop hearing the others.
            log.exception("the enrolment of %s cannot be read", speaker)
            return None
