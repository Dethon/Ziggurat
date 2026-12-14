FROM mcr.microsoft.com/playwright:v1.66.0-noble

WORKDIR /app

# The registry install plus the Camoufox browser bundle are the largest network fetch in this
# repo's images, and they run alongside ~19 sibling builds during `compose up --build`. npm's
# stock budget is 2 retries, and it covers the registry leg ONLY -- `camoufox fetch` pulls the
# browser through its own code and ignores npm config entirely -- so the whole step gets an outer
# retry as well. Same class of failure as the pip one documented in tse-extractor/Dockerfile.
ENV NPM_CONFIG_FETCH_RETRIES=5 \
    NPM_CONFIG_FETCH_RETRY_MAXTIMEOUT=120000 \
    NPM_CONFIG_FETCH_TIMEOUT=300000

# Each camoufox release is stamped with the browser build released beside it, and `camoufox fetch`
# installs exactly that one, so the browser changes only when this version does -- updating
# Camoufox is bumping it. 0.5.9 pairs with 158.0.1-beta.41. Never go below 156.0.1-beta.32: every
# build before it installed uBlock Origin once per window, and a request then waited on a listener
# that had gone away, stalling the whole browser a few parallel browses in (daijro/camoufox#185).
# Its peer range says playwright-core <1.63, but the version here must match the .NET client's, and
# with the patches below it passes the integration suite -- hence --legacy-peer-deps.
RUN set -eu; \
    for attempt in 1 2 3; do \
        if npm install --legacy-peer-deps camoufox@0.5.9 playwright-core@1.66.0 && npx camoufox fetch; then \
            exit 0; \
        fi; \
        echo "camoufox fetch attempt ${attempt} failed; retrying in 15s"; \
        sleep 15; \
    done; \
    echo "camoufox fetch failed after 3 attempts"; \
    exit 1

# Guard a playwright-core crash on locationless uncaught page errors (see patch-playwright.js).
COPY patch-playwright.js .
RUN node patch-playwright.js

# Playwright's client/server version check is an exact minor match, so playwright-core here must
# track Microsoft.Playwright in the .NET projects. Since 1.64 it sends a request-interception field
# Camoufox's build does not describe, which failed every route and every context restored from
# storage state (see patch-interception.js).
COPY patch-interception.js .
RUN node patch-interception.js

# Since 1.65 it also sends a download field Camoufox's build does not describe, which failed every
# new context (see patch-downloads.js).
COPY patch-downloads.js .
RUN node patch-downloads.js

# 1.65 also names elements by a property that crashes Camoufox's page once two script worlds have
# read it (see patch-labelledby.js).
COPY patch-labelledby.js .
RUN node patch-labelledby.js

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
