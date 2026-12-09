#!/bin/sh
# Maps the single STT_BACKEND env var (cpu|gpu, default gpu) onto Lemonade's whisper.cpp
# device selection (config.json — the same mechanism Lemonade's docker docs use for
# llamacpp), sets the decode-quality flags via whispercpp.args (appended verbatim to the
# spawned whisper-server command line) — the Wyoming-era VAD/prompt/beam trio plus the
# short-phrase knobs (non-speech-token suppression, best-of, VAD padding and minimum speech
# duration) — and pre-pulls the model, registering it first when it is a `user.` one. Both
# tiers run the same model, so the hub needs no corresponding setting; everything here is
# container-side only. The NPU/flm tier ignores whispercpp.* entirely.
set -eu

BACKEND="${STT_BACKEND:-gpu}"
# One image, two jobs: a household's kit runs it for speech (whisper and Kokoro, beside its voice
# server) and the deployment for memory's embeddings. Each of the three models below follows the
# knobs' rule further down — unset takes the default, set-but-empty means this container does not
# serve it: it is neither pulled nor pinned, so neither job holds the other's models in memory.
# Pre-pull target only. Keep in sync with the hub's Stt__OpenAi__Model if you override it;
# a mismatch just means the wrong model is warmed and the right one downloads lazily.
MODEL="${STT_MODEL-Whisper-Large-v3-Turbo}"
# Only for a `user.` model, which is in no registry until we put it there: an org/repo:file.bin
# reference to its ggml weights. Lemonade resolves checkpoints against HuggingFace/ModelScope
# only — a local path is not a thing it accepts — so a self-converted model must be published
# before it can be named here.
MODEL_CHECKPOINT="${STT_MODEL_CHECKPOINT:-}"
# Pre-pull target only, same as MODEL. Keep in sync with the agent's Memory:Embedding:Model;
# a mismatch just means the wrong model is warmed and the right one loads on first recall,
# which is the several-second cold start this pre-pull exists to remove.
EMBEDDING_MODEL="${EMBEDDING_MODEL-Qwen3-Embedding-0.6B-GGUF}"
# Same again for TTS. Keep in sync with the hub's Tts__OpenAi__Model; a mismatch just means
# the wrong voice is warmed and the right one downloads on the first reply.
TTS_MODEL="${TTS_MODEL-kokoro-v1}"
# llama.cpp's context, which here is the embedding model's alone — llamacpp serves nothing else in
# this container. Lemonade auto-tunes the context to the loaded model's maximum, 32768 for
# Qwen3-Embedding, and llama.cpp allocates the KV cache for the whole of it up front: measured on
# prod, 4.6 GiB for a model whose weights are under a gigabyte, which filled the iGPU's 4 GiB
# carveout and pushed the overflow into GTT with whisper already resident. Every embedding this
# stack asks for is one memory statement, a forget query or a three-user-turn recall window, but
# that window is bounded by what a person types rather than by anything here: 4096 was measured
# overflowing on a real recall, so this is 8192. Raise it again if the overflow comes back — the KV
# cache scales with it, and even 8192 costs about a quarter of what auto-tune was allocating.
# Set empty to pass no --ctx-size at all and leave auto-tune to it.
EMBEDDING_CTX_SIZE="${EMBEDDING_CTX_SIZE-8192}"

# ${VAR-default}: unset inherits the tuned default, set-but-empty disables that flag.
# whisper-server's own beam default is -1 (greedy); 5 matches the old wyoming-whisper, and
# best-of 5 matches OpenAI's against whisper.cpp's 2 (it applies on temperature fallback).
# The initial prompt biases spelling/vocabulary toward Castilian assistant turns; it must
# not contain double quotes (it is embedded in config.json as a quoted argument) and must
# stay free of meta-language — the earlier "…p. ej. Valladolid." tail was observed being
# emitted verbatim as a transcript on short, quiet audio. This is only the fallback for
# callers that are not the hub: the hub posts its own per-request prompt
# (Stt.OpenAi.Prompt), which replaces this one for that request.
BEAM_SIZE="${STT_BEAM_SIZE-5}"
BEST_OF="${STT_BEST_OF-5}"
SUPPRESS_NST="${STT_SUPPRESS_NST-1}"
VAD_THRESHOLD="${STT_VAD_THRESHOLD-0.6}"
VAD_SPEECH_PAD_MS="${STT_VAD_SPEECH_PAD_MS-150}"
VAD_MIN_SPEECH_MS="${STT_VAD_MIN_SPEECH_MS-150}"
INITIAL_PROMPT="${STT_INITIAL_PROMPT-Asistente de voz en español de España. Órdenes breves de domótica, temporizadores, listas de la compra, música y preguntas generales.}"

case "$BACKEND" in
  cpu)  WHISPER_BACKEND="cpu" ;;
  gpu)  WHISPER_BACKEND="vulkan" ;;
  npu)  echo "STT_BACKEND selects the whisper.cpp device, whose NPU option is Windows-only. The Linux NPU tier goes through Lemonade's separate 'flm' recipe instead: leave STT_BACKEND on cpu or gpu and apply docker-compose.override.npu.yml with STT_MODEL set to an flm-recipe ASR model." >&2
        exit 1 ;;
  *)    echo "Unknown STT_BACKEND '$BACKEND' (expected cpu|gpu)" >&2; exit 1 ;;
esac

# One directory for lemond's cache and its config, and it is the mounted one. lemond has kept
# them apart since v11.8 — JSON state in ~/.config/lemonade, which nothing mounts — and on boot it
# moves a config.json it finds in the cache directory over there, but only when none is there
# yet. Left to that, the config written below is read on a container's first boot and ignored on
# every restart of it, and user_models.json is gone on a recreate. Both are named on lemond's
# command line at the bottom so neither happens.
CONFIG_DIR="${LEMONADE_CONFIG_DIR:-$HOME/.cache/lemonade}"
mkdir -p "$CONFIG_DIR"

# Unconditional: every caller asks for verbose_json for its avg_logprob, and whisper-server answers
# that with a second encoder pass for language_probabilities, which nothing reads — 0.55 s of a
# 1.2 s decode on ai370's iGPU, whatever language the request names (the decode itself still
# auto-detects when told "auto"). Lemonade forwards no per-request field to turn it off.
WHISPER_ARGS="--no-language-probabilities"
if [ -n "$BEAM_SIZE" ]; then
  WHISPER_ARGS="$WHISPER_ARGS --beam-size $BEAM_SIZE"
fi
if [ -n "$BEST_OF" ]; then
  WHISPER_ARGS="$WHISPER_ARGS --best-of $BEST_OF"
fi
# Non-speech tokens are what the round-1 eval saw come out as "[Música]" and YouTube
# boilerplate on near-unintelligible audio.
if [ -n "$SUPPRESS_NST" ]; then
  WHISPER_ARGS="$WHISPER_ARGS --suppress-nst"
fi
# The \" survive into config.json as JSON escapes, so the prompt reaches whisper-server as
# one quoted argument (lemond's parse_custom_args honors the quotes).
if [ -n "$INITIAL_PROMPT" ]; then
  WHISPER_ARGS="$WHISPER_ARGS --prompt \\\"$INITIAL_PROMPT\\\""
fi

# Silero VAD trims non-speech before the decoder (fewer silence/noise hallucinations);
# threshold 0.6 rejects borderline noise wakes — the 2026-07 gibberish protection carried
# over from wyoming-whisper, same rollback signal (quiet/far speech getting "ignored").
# whisper.cpp doesn't bundle the model, so fetch it once into the cache volume. Fail-open:
# an unreachable HF means this boot runs without VAD, never a crash loop.
VAD_MODEL="$CONFIG_DIR/vad/ggml-silero-v5.1.2.bin"
if [ -n "$VAD_THRESHOLD" ] && [ -n "$MODEL" ]; then
  if [ ! -s "$VAD_MODEL" ]; then
    mkdir -p "$CONFIG_DIR/vad"
    curl -fsSL --max-time 120 -o "$VAD_MODEL.tmp" \
      "https://huggingface.co/ggml-org/whisper-vad/resolve/main/ggml-silero-v5.1.2.bin" \
      && mv "$VAD_MODEL.tmp" "$VAD_MODEL" \
      || { rm -f "$VAD_MODEL.tmp"; echo "lemonade: VAD model download failed; starting without VAD" >&2; }
  fi
  if [ -s "$VAD_MODEL" ]; then
    WHISPER_ARGS="$WHISPER_ARGS --vad --vad-model $VAD_MODEL --vad-threshold $VAD_THRESHOLD"
    # Inside this branch only: these are VAD arguments, and a boot that fell back to no-VAD
    # must not pass them. whisper.cpp pads a VAD segment by 30 ms, tight enough to clip a
    # leading plosive off a one-word command, and discards speech shorter than 250 ms
    # outright — both are exactly the short-command case.
    if [ -n "$VAD_SPEECH_PAD_MS" ]; then
      WHISPER_ARGS="$WHISPER_ARGS --vad-speech-pad-ms $VAD_SPEECH_PAD_MS"
    fi
    if [ -n "$VAD_MIN_SPEECH_MS" ]; then
      WHISPER_ARGS="$WHISPER_ARGS --vad-min-speech-duration-ms $VAD_MIN_SPEECH_MS"
    fi
  fi
fi
WHISPER_ARGS="${WHISPER_ARGS# }"

# A plain overwrite is fine — lemond merges its own defaults back over every key we leave out, on
# every boot, which is also why none of this can be edited into the config volume by hand: the edit
# would not survive a restart.
#
# The context has exactly one route, and the two that look like routes are not. It cannot go through
# llamacpp.args: --ctx-size is on lemond's reserved list ("managed by Lemonade and cannot be
# overridden"), and a reserved argument does not degrade to being ignored — the model fails to load
# and every embedding request 500s. And the global ctx_size key alone is migrated away on boot
# ("Migrating config: ctx_size 4096 -> -1 (auto-tune enabled)"), because a config arriving without
# config_version reads as an old one that predates auto-tune. Declaring the version we are actually
# writing is what stops that migration, so ctx_size survives to be honoured.
#
# If a future lemond migrates it anyway, this degrades to auto-tune at the model's maximum, which is
# the memory cost this exists to avoid but is not an outage. Never reach for llamacpp.args again.
CTX_CONFIG=""
if [ -n "$EMBEDDING_CTX_SIZE" ]; then
  CTX_CONFIG="  \"ctx_size\": $EMBEDDING_CTX_SIZE,"
fi

# The llama.cpp backend the embeddings run on (cpu|vulkan|rocm|cuda); unset leaves it to Lemonade's
# auto. A host whose GPU no Vulkan driver here can see — an NVIDIA card under WSL, given to the
# container by docker-compose.override.nvidia.yml — names cuda, or auto falls back to the CPU, where
# memory's embeddings timed out under a few turns at once. Whisper has no CUDA build in Lemonade, so
# STT_BACKEND is unaffected.
LLAMACPP_CONFIG=""
if [ -n "${LLAMACPP_BACKEND:-}" ]; then
  LLAMACPP_CONFIG="  \"llamacpp\": { \"backend\": \"$LLAMACPP_BACKEND\" },"
fi

cat > "$CONFIG_DIR/config.json" <<EOF
{
  "config_version": 2,
$CTX_CONFIG
$LLAMACPP_CONFIG
  "whispercpp": { "backend": "$WHISPER_BACKEND", "args": "$WHISPER_ARGS" }
}
EOF

# /api/v1/pull doubles as the registration endpoint: a `user.` model must arrive with its recipe
# and checkpoints or Lemonade answers a 400 demanding the very `user.` namespace it was given
# (the same misleading error the FLM tier hits — see docker-compose.override.npu.yml). A built-in
# model is named alone; sending registration fields for one would claim a name we do not own.
case "$MODEL" in
  "")
    PULL_PAYLOAD=""
    ;;
  user.*)
    if [ -z "$MODEL_CHECKPOINT" ]; then
      echo "STT_MODEL '$MODEL' is a user model, so STT_MODEL_CHECKPOINT must name its ggml checkpoint (org/repo:file.bin)" >&2
      exit 1
    fi
    PULL_PAYLOAD="{\"model_name\": \"$MODEL\", \"recipe\": \"whispercpp\", \"checkpoints\": {\"main\": \"$MODEL_CHECKPOINT\"}, \"labels\": [\"transcription\"]}"
    ;;
  *)
    PULL_PAYLOAD="{\"model_name\": \"$MODEL\"}"
    ;;
esac

echo "lemonade: whispercpp.backend=$WHISPER_BACKEND llamacpp.backend=${LLAMACPP_BACKEND:-auto} model=$MODEL embedding=$EMBEDDING_MODEL ctx_size=$EMBEDDING_CTX_SIZE tts=$TTS_MODEL args=$WHISPER_ARGS"
# Echoed before the STT_CONFIG_ONLY seam so the payloads are assertable without a server or
# registry. Every model this container serves is pinned, not merely pre-pulled — see the warmup
# block below for why.
if [ -n "$PULL_PAYLOAD" ]; then
  echo "lemonade: stt pull payload=$PULL_PAYLOAD"
fi
for PIN_MODEL in "$MODEL" "$EMBEDDING_MODEL" "$TTS_MODEL"; do
  if [ -n "$PIN_MODEL" ]; then
    echo "lemonade: pin payload={\"model_name\": \"$PIN_MODEL\", \"pinned\": true}"
  fi
done

# Test seam: config-mapping can be verified without starting the server (no GPU, no model pull).
if [ "${STT_CONFIG_ONLY:-0}" = "1" ]; then
  exit 0
fi

# Pre-pull every model this container serves once the server is up, then load each of them
# pinned: Lemonade's eviction score favours dropping fast-loading models, and an unpinned
# model that merely looks warmed can be evicted — the next utterance, recall or reply then
# pays the several-second load this whole block exists to remove. The loaded-model limit is
# applied per model type, so the three pins displace nothing. Best-effort by design.
(
  i=0
  while [ "$i" -lt 60 ]; do
    sleep 2
    if curl -fsS "http://127.0.0.1:13305/api/v1/health" >/dev/null 2>&1; then
      if [ -n "$PULL_PAYLOAD" ]; then
        curl -fsS -X POST "http://127.0.0.1:13305/api/v1/pull" \
          -H "Content-Type: application/json" \
          -d "$PULL_PAYLOAD" >/dev/null 2>&1 \
          || echo "lemonade: pulling $MODEL failed; it will download on the first utterance" >&2
      fi
      for PIN_MODEL in "$EMBEDDING_MODEL" "$TTS_MODEL"; do
        [ -n "$PIN_MODEL" ] || continue
        curl -fsS -X POST "http://127.0.0.1:13305/api/v1/pull" \
          -H "Content-Type: application/json" \
          -d "{\"model_name\": \"$PIN_MODEL\"}" >/dev/null 2>&1 \
          || echo "lemonade: pulling $PIN_MODEL failed; it will download on first use" >&2
      done
      # Says so when a pin does not take, rather than leaving a model that looks pinned and
      # is not: an unpinned model can be evicted, and the next call then pays the load again.
      for PIN_MODEL in "$MODEL" "$EMBEDDING_MODEL" "$TTS_MODEL"; do
        [ -n "$PIN_MODEL" ] || continue
        curl -fsS -X POST "http://127.0.0.1:13305/api/v1/load" \
          -H "Content-Type: application/json" \
          -d "{\"model_name\": \"$PIN_MODEL\", \"pinned\": true}" >/dev/null 2>&1 \
          || echo "lemonade: pinning $PIN_MODEL failed; it may be evicted" >&2
      done
      exit 0
    fi
    i=$((i + 1))
  done
) &

# The positionals are [cache_dir] [config_dir]; see CONFIG_DIR above for why they are the same.
exec ./lemond "$CONFIG_DIR" "$CONFIG_DIR" --host 0.0.0.0 --port 13305