# 07 — A bound on what a conversation, and the sandbox, can use

Status: needs-triage

First, and alone worth shipping: memory, pids and CPU limits on `mcp-sandbox` in the kit's compose,
held by a conformance test, so a runaway command costs the sandbox and not the host. Then a bound per
conversation, which needs a writable cgroup v2 subtree the container does not have as deployed.

## Done: the container's bounds

`mem_limit`/`memswap_limit` (`SANDBOX_MEMORY`, default 8g, no swap), `pids_limit` (`SANDBOX_PIDS`,
2048) and `cpus` (`SANDBOX_CPUS`, no bound unless set: Docker refuses a count above the host's) on the kit's `mcp-sandbox`, each set in the kit's `.env`. The
deployment's host has 24 threads and 26 GiB, with the sandbox idle at ~100 MiB and 19 pids
(2026-12-05), so its `.env` can raise them. Not deployed.

Left: the bound per conversation.
