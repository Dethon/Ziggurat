# 07 — A bound on what a conversation, and the sandbox, can use

Status: needs-triage

First, and alone worth shipping: memory, pids and CPU limits on `mcp-sandbox` in the kit's compose,
held by a conformance test, so a runaway command costs the sandbox and not the host. Then a bound per
conversation, which needs a writable cgroup v2 subtree the container does not have as deployed.
