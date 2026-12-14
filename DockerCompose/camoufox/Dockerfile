FROM mcr.microsoft.com/playwright:v1.66.0-noble

WORKDIR /app

# The registry install plus the Camoufox browser bundle are the largest network fetch in this
# repo's images, and they run alongside ~19 sibling builds during `compose up --build`. npm's
# stock budget is 2 retries, and it covers the registry leg ONLY -- `camoucat fetch` pulls the
# browser through its own code and ignores npm config entirely -- so the whole step gets an outer
# retry as well. Same class of failure as the pip one documented in tse-extractor/Dockerfile.
ENV NPM_CONFIG_FETCH_RETRIES=5 \
    NPM_CONFIG_FETCH_RETRY_MAXTIMEOUT=120000 \
    NPM_CONFIG_FETCH_TIMEOUT=300000

# Camoufox's npm package is `camoucat` since upstream renamed itself (the old `camoufox` name only
# installs this one and warns). It is the launcher; the browser build is named apart from it, below.
# Left to itself 0.5.11 fetches 159.0-beta.47, and that build sometimes starts a navigation and
# never asks for its page: a click then waits out its whole timeout. Seen only on a busy machine
# (about three browser tests in sixteen suite runs beside a second suite), and never on
# 158.0.1-beta.41 under the same launcher and load, so that is the build named. Move it only to a
# build that has been soaked the same way.
# The three commands in this order and no other: left alone the launcher fetches and launches the
# build its own release is paired with (159.0-beta.47), at build time or at the next launch, so
# naming another takes a recorded choice; `set` records it, and keeps a build active only if it is
# installed already; `fetch` clears what `sync` read, and without a version ignores the choice.
# The check after check-fingerprint.js is what holds this.
# Never go below 156.0.1-beta.32: every build before it
# installed uBlock Origin once per window, and a request then waited on a listener that had gone
# away, stalling the whole browser a few parallel browses in (daijro/camoufox#185).
# Playwright's client/server version check is an exact minor match, so playwright-core here must
# track Microsoft.Playwright in the .NET projects. The package's peer range says playwright-core
# <1.63, and with the patches below it passes the integration suite -- hence --legacy-peer-deps.
RUN set -eu; \
    for attempt in 1 2 3; do \
        if npm install --legacy-peer-deps camoucat@0.5.11 playwright-core@1.66.0 \
            && npx camoucat fetch official/158.0.1-beta.41 \
            && npx camoucat sync \
            && npx camoucat set official/stable/158.0.1-beta.41; then \
            exit 0; \
        fi; \
        echo "camoucat fetch attempt ${attempt} failed; retrying in 15s"; \
        sleep 15; \
    done; \
    echo "camoucat fetch failed after 3 attempts"; \
    exit 1

# Guard a playwright-core crash on locationless uncaught page errors (see patch-playwright.js).
COPY patch-playwright.js .
RUN node patch-playwright.js

# Since 1.65 it sends a download field Camoufox's build does not describe, which failed every
# new context (see patch-downloads.js).
COPY patch-downloads.js .
RUN node patch-downloads.js

# 1.65 also names elements by a property that crashes Camoufox's page once two script worlds have
# read it (see patch-labelledby.js).
COPY patch-labelledby.js .
RUN node patch-labelledby.js

# Since 1.64 it sends an interception field the pinned build does not describe, which failed every
# route and every context made with storage state (see patch-interception.js).
COPY patch-interception.js .
RUN node patch-interception.js

# Since 1.66 it marks every script it runs as a user gesture, by a field Camoufox's build does not
# describe, which failed every evaluation (see patch-usergesture.js).
COPY patch-usergesture.js .
RUN node patch-usergesture.js

# The .NET client never acks a screencast frame, and 1.63's server waits for that ack before the
# next one, so a login handoff's live view froze on its first frame (see patch-screencast-ack.js).
COPY patch-screencast-ack.js .
RUN node patch-screencast-ack.js

# The device is pinned (see fingerprint.js): a package that no longer accepts a saved
# fingerprint, or presents it differently from one launch to the next, fails the build here.
COPY check-fingerprint.js fingerprint-fixture.json.gz ./
RUN node check-fingerprint.js

# That check launched the browser, as the server will. A launcher left without that choice would
# have fetched its paired build there, silently: the build named above is the only one installed.
RUN test "$(ls /root/.cache/camoucat/browsers/official)" = "$(ls /root/.cache/camoucat/browsers/official | grep '^158\.0\.1-beta\.41-')"

# Node as PID 1 reaps nothing, so a browser process that exited unwaited stayed a zombie - a test
# under a busy suite could not remove its container over one Docker could not kill. tini is PID 1
# instead: it reaps, and hands the stop signal on to node.
RUN apt-get update && apt-get install -y --no-install-recommends tini && rm -rf /var/lib/apt/lists/*
ENTRYPOINT ["/usr/bin/tini", "--"]

COPY fingerprint.js server.js ./

# Where the fingerprint lives; the compose service mounts its named volume here. No VOLUME line:
# that would hand every ad-hoc container (a test fixture, a docker run) an anonymous volume.
RUN mkdir -p /data

EXPOSE 9377

CMD ["node", "server.js"]
