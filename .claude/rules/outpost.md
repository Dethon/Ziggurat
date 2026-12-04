---
paths:
  - "McpServerOutpost/**"
  - "Domain/Outposts/**"
  - "DockerCompose/docker-compose.yml"
  - "DockerCompose/.env"
  - "Infrastructure/Tunnels/TunnelledOutposts.cs"
  - "Infrastructure/Agents/OutpostEndpoints.cs"
  - "scripts/run-outpost.sh"
---

# The Outpost

- **Not part of the deployment**: no Dockerfile, compose service or `appsettings.json`; a single-file binary run on someone's own machine, configured by flags. It alone may add a configuration source (`OutpostFlags`): a typed flag must beat a same-named environment variable.
- **An outpost is a household's own server on the tunnel** (`tunnel.md`): Kestrel on loopback, no open port, and the deployment dials no address a machine supplied. `OutpostSettings.Mcp` is **computed, never bound**, so no deployment variable reaches it. It checks call tokens like every server.
- **The credential is never a flag**: `CREDENTIAL` in the environment (a command line is visible to every process). `--credential` and `--sharedsecret` are refused, as are the retired `--advertise`/`--port` — refused, never ignored, so an upgrading operator learns. There is no registration API and no `OUTPOSTS__SHAREDSECRET` (`DeploymentConformanceTests`).
- **An outpost is one because the operator minted its credential for `outpost-<NAME>`**; nothing a machine sends makes it one. The prefix keeps an outpost `vault` from replacing the household's own `vault`. `--name` must be a valid server name.
- The agent offers only the turn's household's connected (not paused) machines, as dynamic endpoints (ADR 0027): a dropped machine costs the session that machine alone. `OutpostEvent` on open and close is the only trace a machine was there; a resumed tunnel emits none.
- The filesystem side is `virtual-filesystem.md`'s; ADRs 0027/0028 still hold on the tunnel.
- Smoke runs the binary on `smoke-machine` (the kit's smoke override), its tunnel opened to the local Caddy with the deployment's host pinned there, **never by the host's resolver** (which resolves to prod).
