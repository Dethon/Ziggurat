# The checkpoint and the torch that reads it stay in this stage: what serves is ONNX and NumPy. The lines down to torch
# are McpChannelVoice/Dockerfile's own, word for word, so that a box building both downloads torch once.
FROM python:3.13-slim AS models

# pip's own policy gives up after ~99 s and calls an index it could not read an empty one: "Could not find a version
# that satisfies the requirement torch (from versions: none)", with the uplink full of twenty other images' layers.
ENV PIP_DEFAULT_TIMEOUT=60 \
    PIP_RETRIES=10 \
    PIP_NO_CACHE_DIR=1

# A layer each, so that a download that failed is the only one done again.
RUN pip install --index-url https://download.pytorch.org/whl/cpu "torch==2.14.1" "torchaudio==2.11.0"
RUN pip install "numpy==2.4.6" "onnx==1.24.0" "onnxruntime==1.32.0"

# PS4 (Apache-2.0): its model's code and its weights, one pinned revision of one repository.
ADD https://huggingface.co/TaurenMountain/PS4/resolve/8feb7a1b3da1264659f155c42bfb40a5be88d730/inference.py /src/ps4/inference.py
ADD https://huggingface.co/TaurenMountain/PS4/resolve/8feb7a1b3da1264659f155c42bfb40a5be88d730/checkpoint_epoch037.pt /src/ps4/checkpoint.pt
# Checked here and not by ADD --checksum, which the builder the tests use does not know.
RUN printf '%s  %s\n' \
        172f22339c79c29e46b1e213e91f822fb46b13d95cd3c90bfc93b8b007ea004e /src/ps4/inference.py \
        3d5621c89e4af7d6a42180604aa191962636826b244c86cc3ac5bc2508064196 /src/ps4/checkpoint.pt \
    | sha256sum -c -

COPY export.py spectrum.py /export/
RUN python /export/export.py /src/ps4 /models

FROM python:3.13-slim
RUN pip install --no-cache-dir --retries 10 --timeout 60 \
        "numpy==2.4.6" "onnxruntime==1.32.0" "soundfile==0.14.0" "flask==3.1.3" "gunicorn==27.0.1"
COPY --from=models /models /models
COPY app.py models.py spectrum.py voices.py /opt/tse/
ENV MODEL_DIR=/models \
    VOICES_DIR=/voices
EXPOSE 9098
# One worker: each would hold its own copy of the models. --timeout is for its start alone, which reads every
# enrolment. --no-control-socket: unused, and its place under $HOME is not the runtime user's to write.
ENTRYPOINT ["gunicorn", "--chdir", "/opt/tse", "--workers", "1", "--threads", "8", "--timeout", "300", \
    "--bind", "0.0.0.0:9098", "--no-control-socket", "app:app"]
