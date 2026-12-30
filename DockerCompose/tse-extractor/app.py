"""Everybody enrolled, each alone, out of one recording of a noisy room. Which of them was speaking is the hub's to say.

    POST /extract?satellite=<id>   a 16 kHz mono WAV
      200 {"voices": [{"speaker": <account id>, "levelDb": <how loud it was, against the recording whole>,
                       "audio": <base64 WAV, as long as the recording and always about as loud>}, ...]}
      400 no such recording      404 nobody is enrolled      409 the satellite has asked again since
    GET /health
"""
import base64
import io
import logging
import os
import threading

import numpy as np
import onnxruntime as ort
import soundfile as sf
from flask import Flask, request

import voices
from models import Models

logging.basicConfig(level=logging.INFO)
log = logging.getLogger(__name__)

app = Flask(__name__)
models = Models(os.environ.get("MODEL_DIR", "/models"), int(os.environ.get("TSE_THREADS") or 0))
enrolled = voices.Enrolled(os.environ.get("VOICES_DIR", "/voices"), models)
log.info("%d voice(s) enrolled", len(enrolled.voices()))

# A satellite asks at every pause of the person speaking and drops the question when they go on. Nothing here is told
# of a caller that hung up, so its next question is what ends the one before: left to finish, it would hold the cores
# the new one is waiting for.
_asked = {}
_asking = threading.Lock()


@app.get("/health")
def health():
    return {"status": "ready", "speakers": sorted(enrolled.voices())}


@app.post("/extract")
def extract():
    satellite = request.args.get("satellite", "")
    try:
        recording = voices.read(io.BytesIO(request.get_data()))
    except (ValueError, sf.LibsndfileError) as bad:
        return {"error": str(bad)}, 400
    targets = enrolled.voices()
    if not targets:
        return {"error": "nobody is enrolled"}, 404

    run = ort.RunOptions()
    # What a run took is given back after it: kept, one ten-second recording left 1.6 GB held for good (0.3 so), and
    # it took 8% longer (2026-12-30).
    run.add_run_config_entry("memory.enable_memory_arena_shrinkage", "cpu:0")
    with _asking:
        before, _asked[satellite] = _asked.get(satellite), run
    if before is not None:
        before.terminate = True
    try:
        alone = models.extract(recording, list(targets.values()), run)
    except Exception:
        if run.terminate:
            return {"error": "asked again since"}, 409
        raise
    finally:
        with _asking:
            if _asked.get(satellite) is run:
                del _asked[satellite]
    whole = level(recording)
    return {"voices": [{"speaker": speaker, "levelDb": round(level(audio) - whole, 1), "audio": wav(loud(audio))}
                       for speaker, audio in zip(targets, alone)]}


def level(audio):
    return 10 * float(np.log10(np.mean(audio ** 2) + 1e-12))


def loud(audio):
    """At one level whatever the distance. But nothing is made of next to nothing: where the voice was not there to
    extract, what is left is residue, and raised to full scale it is noise the transcriber finds words in."""
    peak = float(np.abs(audio).max(initial=0))
    return audio * (.9 / peak) if peak > 1e-3 else audio


def wav(audio):
    out = io.BytesIO()
    sf.write(out, audio, voices.RATE, format="WAV", subtype="PCM_16")
    return base64.b64encode(out.getvalue()).decode()
