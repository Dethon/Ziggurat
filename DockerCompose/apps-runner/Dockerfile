# Where a built app's background script runs (.claude/rules/apps.md, "The apps runner"): a launcher that
# starts one Deno process per run, with no permissions. Agent-written code runs here and in apps-browser
# and nowhere else, never beside the apps server's credential, Redis or volume; this container holds none
# of them (DeploymentConformanceTests).
#
# Pinned by version and digest: what a process with no permissions can reach is this Deno's own doing,
# and AppsRunnerTests measured this one. Bump both together and run them.
FROM denoland/deno:alpine-2.9.8@sha256:75749604f68aea01d39bead15fd1c86343639e44eb8c58ab051da8a924799d01

# No module cache or update check: nothing is fetched, and the filesystem is read-only.
ENV DENO_NO_UPDATE_CHECK=1
WORKDIR /runner
COPY launcher.mjs bootstrap.mjs ./

USER deno
EXPOSE 8080

# The launcher listens, starts scripts through sh, and keeps Deno's own files in memory, which is all it calls
# libc and lists a directory for; it writes and dials nothing.
ENTRYPOINT ["/bin/deno", "run", "--no-prompt", "--no-remote", "--no-npm", "--no-config", "--no-lock", "--no-code-cache", \
            "--allow-net=0.0.0.0:8080", "--allow-run=/bin/sh", \
            "--allow-ffi=/usr/local/lib/glibc/libc.so.6", "--allow-read=/usr/local/lib/glibc", \
            "/runner/launcher.mjs"]
