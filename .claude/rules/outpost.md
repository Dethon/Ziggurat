---
paths:
  - "McpServerOutpost/**"
  - "Domain/Outposts/**"
  - "Infrastructure/Tunnels/TunnelledOutposts.cs"
  - "Infrastructure/Agents/*Outpost*.cs"
  - "scripts/run-outpost.sh"
---

# The outpost

- **Not part of the deployment**: no Dockerfile, compose service or `appsettings.json`; a single-file binary on someone's own machine, configured by flags. It alone adds a configuration source (`OutpostFlags`), so a typed flag beats a same-named environment variable.
- **It is a household's own server on the tunnel** (`tunnel.md`): Kestrel on loopback, no open port. `OutpostSettings.Mcp` is **computed, never bound**, so no deployment variable reaches it.
- **The credential is never a flag**: `CREDENTIAL` in the environment. Retired flags are refused, never ignored, so an upgrading operator learns.
- **It is one because the operator minted its credential for `outpost-<NAME>`**; nothing a machine sends makes it one.
- A dropped machine costs the session that machine alone (ADR 0027). `OutpostEvent` on open and close is the only trace it was there.
- A mount from an outpost at any address but `outpost:<NAME>` is not mounted, or it would pass for a deployment mount and be served into sandbox commands. `--jailed` is asked by every operation. Never a landing target. A subagent sees outposts only when its parent's and its own `UsesOutposts` are both true (ADR 0028).
- Smoke runs it on `smoke-machine` with the deployment's host pinned to the local Caddy, **never by the host's resolver**, which resolves to prod.
