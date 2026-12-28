# syntax=docker/dockerfile:1

# One Blender whatever the machine: blender.org's build, or on arm64 Ubuntu's of the same version.
ARG BLENDER_VERSION=5.0.1

# The root launcher and the per-exec FUSE daemon (sandbox-runtime/): the container's entrypoint,
# which starts the server as a uid of its own and runs each command as PUID with the session's other
# mounts at /vfs. Static, so nothing in the runtime image can break them.
FROM rust:1.97.1-slim AS runtime-build
WORKDIR /src/sandbox-runtime
COPY ["sandbox-runtime/", "./"]
RUN target="$(uname -m)-unknown-linux-musl" \
 && rustup target add "$target" \
 && cargo build --release --locked --target "$target" \
 && mkdir -p /out \
  && cp "target/$target/release/sandbox-launcher" "target/$target/release/vfs-daemon" "target/$target/release/vfs-action" /out/

# Blender as blender.org builds it, for the GPUs: Ubuntu's is built without HIP RT (AMD's hardware ray
# tracing) and without a single kernel, so it renders Cycles on the CPU alone. HIP RT is off in Blender
# until somebody ticks it, which nobody does with no display, so its default is turned here: the grep
# fails the build if a version words the setting otherwise. Compiled to bytecode here because a command
# cannot write it there. There is no arm64 build, and /out stays empty for one.
# The checksum is blender.org's own for that release (blender-<version>.sha256); a bump changes it, the
# version and the arm64 package's suffix.
FROM ubuntu:26.04 AS blender
ARG BLENDER_VERSION
ARG BLENDER_SHA256=8019580ee1b7262e505f4196a00237ccf743c88d205b38d34201510676e60b09
ARG TARGETARCH
COPY ["McpServerSandbox/blender-requirements.txt", "/tmp/blender-requirements.txt"]
RUN mkdir /out \
 && if [ "${TARGETARCH:-amd64}" = amd64 ]; then \
        apt-get update \
     && apt-get install -y --no-install-recommends ca-certificates curl xz-utils \
     && curl -fsSL -o /tmp/blender.tar.xz \
            "https://download.blender.org/release/Blender${BLENDER_VERSION%.*}/blender-${BLENDER_VERSION}-linux-x64.tar.xz" \
     && echo "$BLENDER_SHA256  /tmp/blender.tar.xz" | sha256sum -c - \
     && tar -xJf /tmp/blender.tar.xz -C /out --strip-components=1 --no-same-owner \
     && rm /tmp/blender.tar.xz \
     && cd "/out/${BLENDER_VERSION%.*}" \
     && sed -i '/use_hiprt: BoolProperty(/,/^    )/s/default=False/default=True/' scripts/addons_core/cycles/properties.py \
     && grep -A4 'use_hiprt: BoolProperty(' scripts/addons_core/cycles/properties.py | grep -q 'default=True' \
     && python/bin/python3.11 -m pip install --no-cache-dir --only-binary=:all: --no-deps \
            -r /tmp/blender-requirements.txt \
     && python/bin/python3.11 -m compileall -q scripts python/lib/python3.11/site-packages; \
    fi

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS base

# Install bash, python3, pip, common CLI tooling
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
        bash \
        python3 \
        python3-pip \
        python3-venv \
        curl \
        ca-certificates \
        git \
        jq \
        unzip \
        gzip \
        ffmpeg \
        fuse3 \
        tini \
 && rm -rf /var/lib/apt/lists/*

# What only the image can carry: a command is unprivileged, so nothing here can be installed by one,
# and an agent works around each absence with a pip package of its own (an OCR engine with a model
# to download, for want of tesseract). Documents (LibreOffice headless for Office files
# and for writing a PDF — there is no LaTeX — poppler, qpdf, Ghostscript, pandoc), OCR with the
# household's languages, images, archives, a compiler for the wheel that has none, and fonts enough
# that a rendered page is not boxes, CJK included.
# A layer of its own, after the one every command needs, so a change here rebuilds only what follows.
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
        libreoffice-writer \
        libreoffice-calc \
        libreoffice-impress \
        poppler-utils \
        qpdf \
        ghostscript \
        pandoc \
        tesseract-ocr \
        tesseract-ocr-eng \
        tesseract-ocr-spa \
        imagemagick \
        libimage-exiftool-perl \
        fonts-liberation \
        fonts-dejavu-core \
        fonts-noto-cjk \
        build-essential \
        python3-dev \
        pkg-config \
        sqlite3 \
        ripgrep \
        zip \
        7zip \
        xz-utils \
        file \
        less \
        tree \
        rsync \
        wget \
 && rm -rf /var/lib/apt/lists/*

# Pictures and models, which no command can apt-install either. ImageMagick's SVG reading is
# librsvg's command and its HEIC and AVIF reading are libheif's plugins: without them `convert` lists
# all three formats and writes nothing. Then the encoders and shrinkers a picture for the web goes
# through, libvips for the picture too large to hold whole, potrace for a bitmap back to a vector,
# Graphviz for a drawn graph. For models, assimp, which converts between the formats, and gltfpack,
# which packs a glTF; Blender is the next layer.
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
        librsvg2-bin \
        libheif-plugin-libde265 \
        libheif-plugin-dav1d \
        webp \
        pngquant \
        optipng \
        gifsicle \
        jpegoptim \
        libvips-tools \
        potrace \
        graphviz \
        assimp-utils \
        gltfpack \
 && rm -rf /var/lib/apt/lists/*

# Blender, run with no display as `blender -b`, and what it opens on the system: EGL and Mesa's drivers
# (EEVEE aborts without them, and no package names them), X's libraries, and AMD's HIP runtime for
# Cycles on an AMD GPU, where the host gives the sandbox its compute node
# (TenantKit/docker-compose.override.rocm.yml). The -dev package because HIP RT looks for the runtime
# and its compiler by their unversioned names, which only it has. On arm64 Ubuntu's Blender, pinned
# (the release pocket keeps it), renders Cycles on the CPU.
ARG BLENDER_VERSION
ARG BLENDER_ARM64_SUFFIX=+dfsg-1ubuntu1
ARG TARGETARCH
COPY --from=blender /out/ /opt/blender/
RUN apt-get update \
 && apt-get install -y --no-install-recommends libegl1 libgl1 libgl1-mesa-dri \
 && if [ "${TARGETARCH:-amd64}" = amd64 ]; then \
        apt-get install -y --no-install-recommends \
            libopengl0 \
            libsm6 \
            libxi6 \
            libxrender1 \
            libxt6t64 \
            libamdhip64-dev \
     && ln -s /opt/blender/blender /usr/local/bin/blender; \
    else \
        apt-get install -y --no-install-recommends \
            "blender=${BLENDER_VERSION}${BLENDER_ARM64_SUFFIX}" \
            "blender-data=${BLENDER_VERSION}${BLENDER_ARM64_SUFFIX}"; \
    fi \
 && rm -rf /var/lib/apt/lists/*

# What a program a command downloads loads at run time. A browser is a download into the home
# (`npx playwright install chromium`), but the shared libraries it names are the system's, and with
# one missing it does not start: every library Playwright's Chromium needs, the full build and the
# headless shell, named here even where another package already brings it, so that dropping that
# package cannot take a browser with it. The colour emoji font is what a page draws them with.
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
        libglib2.0-0t64 \
        libnspr4 \
        libnss3 \
        libatk1.0-0t64 \
        libatk-bridge2.0-0t64 \
        libatspi2.0-0t64 \
        libdbus-1-3 \
        libcups2t64 \
        libexpat1 \
        libxcb1 \
        libxkbcommon0 \
        libasound2t64 \
        libgbm1 \
        libx11-6 \
        libxext6 \
        libxcomposite1 \
        libxdamage1 \
        libxfixes3 \
        libxrandr2 \
        libcairo2 \
        libpango-1.0-0 \
        libudev1 \
        fonts-noto-color-emoji \
 && rm -rf /var/lib/apt/lists/*

# Her log at /sugary is Parquet, and a command analyses it with Polars or DuckDB without installing
# anything. DuckDB — the Python package and the CLI — is pinned to the version the Sugary server
# queries with (DuckDB.NET.Data.Full in McpServerSugary.csproj), so a statement means the same to the
# query tool and to a command. Into the system's own Python, so they import under the minimal PATH a
# command gets.
# The CLI's checksums are GitHub's own digests for those release assets; a version bump changes all three.
ARG DUCKDB_VERSION=2.0.1
ARG DUCKDB_CLI_SHA256_AMD64=b676268be4d39e4e41a904442c9796c9914e645cc085c7505f048f2c992b5eca
ARG DUCKDB_CLI_SHA256_ARM64=84e37891fcc45c887e30220f51a4914995cd8174139e87f8efd311ac83c956a7
ARG POLARS_VERSION=1.44.2
RUN pip install --no-cache-dir --break-system-packages "duckdb==${DUCKDB_VERSION}" "polars==${POLARS_VERSION}" \
 && arch="${TARGETARCH:-amd64}" \
 && if [ "$arch" = arm64 ]; then sum="$DUCKDB_CLI_SHA256_ARM64"; else sum="$DUCKDB_CLI_SHA256_AMD64"; fi \
 && curl -fsSL -o /tmp/duckdb.tar.gz \
        "https://github.com/duckdb/duckdb/releases/download/v${DUCKDB_VERSION}/duckdb-cli-linux-${arch}.tar.gz" \
 && echo "$sum  /tmp/duckdb.tar.gz" | sha256sum -c - \
 && tar -xzf /tmp/duckdb.tar.gz -C /usr/local/bin duckdb \
 && rm /tmp/duckdb.tar.gz \
 && chmod 0755 /usr/local/bin/duckdb

# LibreOffice locks the profile it keeps in the home, and the home is every conversation's: of three
# conversions started together two ended 1 having written nothing. So soffice here is a run with a
# profile of its own, gone when it ends, ahead of the real one on a command's PATH.
RUN printf '%s\n' \
      '#!/bin/sh' \
      '# A profile per run: the home is shared, and LibreOffice locks the one it keeps there.' \
      'profile="$(mktemp -d /tmp/soffice.XXXXXX)" || exit 1' \
      'trap '"'"'rm -rf "$profile"'"'"' EXIT' \
      '/usr/bin/soffice "-env:UserInstallation=file://$profile" "$@"' \
      > /usr/local/bin/soffice \
 && chmod 0755 /usr/local/bin/soffice \
 && ln -s soffice /usr/local/bin/libreoffice

# The Python a command would otherwise pip-install into the home, one venv per conversation: its
# pins and the reason for each are the file's. Into the system's own Python, as DuckDB and Polars are.
# --no-deps because the file is already the whole resolution, so pip installs what it says or fails.
COPY ["McpServerSandbox/python-requirements.txt", "/tmp/python-requirements.txt"]
RUN pip install --no-cache-dir --break-system-packages --only-binary=:all: --no-deps \
        -r /tmp/python-requirements.txt \
 && pip check \
 && rm /tmp/python-requirements.txt

# A built app (McpServerApps) is an npm project with a bundler where the household has a sandbox, so
# a command runs npm here and copies the build's dist/ into /apps. Node's official build, pinned to an
# LTS line that still bundles corepack (Node 25 dropped it), into /usr/local so node, npm, npx and
# corepack are on a command's minimal PATH, with corepack's pnpm and yarn shims enabled here because
# enabling writes beside node, where a command cannot (each fetches its pinned manager into the home on
# first use). --no-same-owner because the tarball's files belong to uid 1000, which is commonly PUID:
# kept, the command user would own what every later command runs.
# The checksums are nodejs.org's SHASUMS256.txt for that release (its signature checked against the
# release keys when pinned); a version bump changes all three.
ARG NODE_VERSION=24.22.3
ARG NODE_SHA256_AMD64=061ec3e3062115705b56b51fa9cc330ab50d34b6969387d4e4b1a50c6809acc2
ARG NODE_SHA256_ARM64=261af2af250dfd7e9f25cf151d1b2713a0adf8f10a9ad116c4947f68627affe8
RUN arch="${TARGETARCH:-amd64}" \
 && if [ "$arch" = arm64 ]; then node_arch=arm64; sum="$NODE_SHA256_ARM64"; else node_arch=x64; sum="$NODE_SHA256_AMD64"; fi \
 && curl -fsSL -o /tmp/node.tar.gz \
        "https://nodejs.org/dist/v${NODE_VERSION}/node-v${NODE_VERSION}-linux-${node_arch}.tar.gz" \
 && echo "$sum  /tmp/node.tar.gz" | sha256sum -c - \
 && tar -xzf /tmp/node.tar.gz -C /usr/local --strip-components=1 --no-same-owner \
        --exclude="node-v${NODE_VERSION}-linux-${node_arch}/CHANGELOG.md" \
        --exclude="node-v${NODE_VERSION}-linux-${node_arch}/LICENSE" \
        --exclude="node-v${NODE_VERSION}-linux-${node_arch}/README.md" \
 && rm /tmp/node.tar.gz \
 && corepack enable

# npm's cache is ~/.npm already, but its global prefix is the root-owned /usr/local, where a command's
# `npm install -g` is refused. npm's own builtin config moves it to the home (npm expands ${HOME}, the
# workspace in a command's minimal environment), and a login shell — every exec is `bash -lc` — finds
# what it installed. Appended, so nothing installed there shadows the image's own tools.
RUN printf '%s\n' 'prefix=${HOME}/.npm-global' > /usr/local/lib/node_modules/npm/npmrc \
 && printf '%s\n' \
      '# npm installs globals into the home (/usr/local/lib/node_modules/npm/npmrc).' \
      'PATH="$PATH:$HOME/.npm-global/bin"' \
      > /etc/profile.d/npm-global.sh

# Commands run with the bounding set dropped and no-new-privs, so a setuid binary gains nothing;
# fusermount3 is the one that would matter once the container holds SYS_ADMIN for FUSE, so it loses
# the bit as well rather than relying on one guard alone.
RUN chmod u-s /usr/bin/fusermount3

# Where each exec's daemon mounts the session's other mounts, linked at /<name>. A mount named like
# an empty system directory would lose its link to it, so those go: the media library's mount is
# `media`. rmdir, not rm -r: a directory the image ever fills is a collision to decide, not delete.
RUN mkdir /vfs && rmdir /media

# The one name every command finds its conversation's workspace at, and where the workspaces are
# kept (the kit gives that a volume). Empty here: the launcher mounts the one from the other for each
# command, and closes the other to everybody but the server (sandbox-runtime/src/workspace.rs).
RUN mkdir /workspace /workspaces

# Those links are what `find /vault` starts from, and find (like du) does not follow a link it is
# given unless asked: without -H it would answer nothing, silently. A login shell — every exec is
# `bash -lc` — gets the reading a person means.
RUN printf '%s\n' \
      '# The session'"'"'s mounts are links into /vfs; start from where they point.' \
      'find() { command find -H "$@"; }' \
      'du() { command du -H "$@"; }' \
      > /etc/profile.d/vfs-links.sh

# The mount point, spelled inside the container. The sandbox mount *is* the container root, so this
# states a truth that already held — and it is what makes the one spelling the filesystem prompt
# teaches work in a command as well as in an argument. Without it the agent has to know the prefix
# is required in the path argument and forbidden three characters later in the command string.
# Keep the target in step with the sandbox filesystem's mount point; a test pins the two together.
RUN ln -s / /sandbox

# An app's tests and build, run where its dependencies can be: the apps mount refuses node_modules. One
# script under two names; root's, so a command cannot change what the next run does.
COPY --chmod=0755 ["McpServerSandbox/app-run", "/usr/local/bin/app-run"]
RUN ln -s app-run /usr/local/bin/app-build

# What the blender-modeling skill looks at, measures and packs a model with: a command, and a module for
# a script inside Blender, linked where Blender says its own are (blender.org's and Ubuntu's differ). Its
# folder is one that exists: COPY makes a missing one with the file's mode, and no command could enter it.
COPY --chmod=0755 ["McpServerSandbox/modelkit/modelkit", "/usr/local/bin/modelkit"]
COPY --chmod=0644 ["McpServerSandbox/modelkit/modelkit.py", "/usr/local/share/modelkit.py"]
RUN modules=$(blender -b --factory-startup --python-expr \
        'import bpy; print("MODULES", bpy.utils.script_paths(subdir="modules")[0])' | sed -n 's/^MODULES //p') \
 && ln -s /usr/local/share/modelkit.py "${modules:?}/modelkit.py"

WORKDIR /app

FROM base-sdk:latest AS dependencies
COPY ["McpServerSandbox/McpServerSandbox.csproj", "McpServerSandbox/"]
RUN dotnet restore "McpServerSandbox/McpServerSandbox.csproj"

FROM dependencies AS publish
ARG BUILD_CONFIGURATION=Release
COPY ["McpServerSandbox/", "McpServerSandbox/"]
WORKDIR "/src/McpServerSandbox"
RUN dotnet publish "./McpServerSandbox.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false /p:BuildProjectReferences=false --no-restore

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
COPY --from=runtime-build /out/sandbox-launcher /out/vfs-daemon /out/vfs-action /usr/local/bin/

# Root on purpose: the launcher owns the switch to PUID/PGID that compose's `user:` used to, starts
# the server as SANDBOX_SERVER_UID and drops every command to PUID. tini reaps what a command
# leaves behind once its exec is over.
ENV SANDBOX_SERVER_UID=1700
ENTRYPOINT ["tini", "--", "sandbox-launcher", "serve", "--", "dotnet", "McpServerSandbox.dll"]
