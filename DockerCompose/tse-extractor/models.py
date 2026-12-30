"""PS4's two halves (export.py), as functions of audio: 16 kHz mono float samples."""
import os
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

import numpy as np
import onnxruntime as ort

import spectrum


def _cores():
    """Physical ones: two threads on one core took 1.6 times as long as one on each (measured on a 5900X)."""
    try:
        blocks = Path("/proc/cpuinfo").read_text().split("\n\n")
        cores = {(b.split("physical id", 1)[1].split("\n")[0], b.split("core id", 1)[1].split("\n")[0])
                 for b in blocks if "core id" in b and "physical id" in b}
        return len(cores) or os.cpu_count() or 1
    except OSError:
        return os.cpu_count() or 1


class Models:
    def __init__(self, directory, threads=0):
        options = ort.SessionOptions()
        options.intra_op_num_threads = threads or _cores()
        # Threads that wait by spinning take the box from everything else on it between two utterances.
        options.add_session_config_entry("session.intra_op.allow_spinning", "0")
        self._separator, self._target = (
            ort.InferenceSession(str(Path(directory) / f"{name}.onnx"), options, providers=["CPUExecutionProvider"])
            for name in ("separator", "target"))
        self._pool = ThreadPoolExecutor(8)

    def target(self, enrolment):
        """Whose voice the separator is to keep."""
        return self._target.run(None, {"power": spectrum.power(enrolment)[None]})[0]

    def extract(self, recording, voices, run=None):
        """Each of those voices alone, as long as the recording: an array of one a row."""
        alone = np.zeros((len(voices), len(recording)), np.float32)
        for start, piece, weight in pieces(recording):
            real, imag = (part[None] for part in spectrum.stft(piece))

            def one(voice):
                kept = self._separator.run(None, {"real": real, "imag": imag, "voice": voice}, run)
                return spectrum.istft(kept[0][0], kept[1][0], len(piece))

            # Side by side on the one set of threads: two voices take 1.15 times one's time so, and twice it in a batch.
            for whole, heard in zip(alone, self._pool.map(one, voices)):
                whole[start:start + len(piece)] += heard * weight
        return alone


def pieces(recording, longest=10 * 16000, joint=8000):
    """(where it starts, itself, how much of it counts at each sample), each fading into the next. What a run takes
    grows with its recording's length, 1.7 GB for two voices in ten seconds, and a person may speak for forty.

    The last is as long as the others, and mostly said already: a voice is followed by what was heard before, and four
    recordings' last seven seconds, alone, came out worse than they went in (the last ten, as in the whole)."""
    end = 0
    while end < len(recording):
        start = max(0, min(end - joint, len(recording) - longest))
        piece = recording[start:start + longest]
        weight = np.ones(len(piece), np.float32)
        if end > 0:
            weight[:end - start] = np.clip(np.arange(joint - end + start, joint) / joint, 0, None)
        end = start + len(piece)
        if end < len(recording):
            weight[-joint:] = 1 - np.arange(joint) / joint
        yield start, piece, weight
