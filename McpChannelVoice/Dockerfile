# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS base
USER $APP_UID
WORKDIR /app

# The speaker model, exported from the checkpoint it was published as. The lines down to torch are the extractor's own
# (DockerCompose/tse-extractor/Dockerfile), word for word, so that a box building both downloads torch once.
FROM python:3.13-slim AS speaker-model-export
ENV PIP_DEFAULT_TIMEOUT=60 \
    PIP_RETRIES=10 \
    PIP_NO_CACHE_DIR=1
RUN pip install --index-url https://download.pytorch.org/whl/cpu "torch==2.14.1" "torchaudio==2.11.0"
RUN pip install "numpy==2.4.6" "onnx==1.24.0" "onnxruntime==1.32.0"
RUN pip install "hydra-core==1.3.8" "omegaconf==2.3.1" "scipy==1.17.1"
# ReDimNet2+ (code MIT, weights Apache-2.0).
ADD https://github.com/lab260ai/redimnet2-plus.git#2a8d6dbd6d85e337a20b1d74ed3323c44bff86c5 /src
ADD --checksum=sha256:57056ea3ff1afcf6d825f0f44abc0a4c68fcdd6738ec36e23017df060712f02b \
    https://huggingface.co/lab260/redimnet2-plus/resolve/8c27e7129ed1f532062e82f507c172ef70a4cfe5/pytorch_model_fsdp.bin \
    /src/checkpoint.bin
COPY McpChannelVoice/speaker-model/export.py /export.py
RUN python /export.py /src /speaker-embedding.onnx

# Alone, so that a test can take the file out of here without building the hub.
FROM scratch AS speaker-model
COPY --from=speaker-model-export /speaker-embedding.onnx /

FROM base-sdk:latest AS dependencies
COPY ["McpChannelVoice/McpChannelVoice.csproj", "McpChannelVoice/"]
RUN dotnet restore "McpChannelVoice/McpChannelVoice.csproj"

FROM dependencies AS publish
ARG BUILD_CONFIGURATION=Release
COPY ["McpChannelVoice/", "McpChannelVoice/"]
WORKDIR "/src/McpChannelVoice"
RUN dotnet publish "./McpChannelVoice.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false /p:BuildProjectReferences=false --no-restore

FROM base AS final
WORKDIR /app
# Any PUID/PGID runs this; 555 not 444, since --chmod also applies to the /app/models it creates, which needs x.
COPY --from=speaker-model --chmod=555 /speaker-embedding.onnx /app/models/speaker-embedding.onnx
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "McpChannelVoice.dll"]
