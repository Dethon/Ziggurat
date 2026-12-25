# Ziggurat

AI agent via WebChat, Telegram, voice and Service Bus on .NET 11, MCP and OpenRouter LLMs.

- **Rust crates** `satellite/`, `speech-typist/`, `sandbox-runtime/` are standalone: no root `Cargo.toml` (they pin different targets); read the crate's own `CLAUDE.md` first. All three pin **one toolchain**, bumped together: an editor runs one proc-macro server. A new crate goes in `linkedProjects` of `.vscode/settings.json` and `.zed/settings.json`.
- **Every server is a container except `McpServerOutpost/`**, which runs on someone's own machine.

## Build & test

- `dotnet test` needs Docker and starts its own containers; `PLAYWRIGHT_HEADLESS=false` to watch.
- Smoke, eval, research and Sugary tiers spend real calls: run only when asked, via the `test-tiers` skill. Never point the smoke stack at the deployment's host.
- The pre-commit hook re-stages formatted `.cs` files **whole**: make the working tree match the commit. It prints naming warnings (`IDE1006`) without failing: rename and commit again.
- Red-Green-Refactor for every feature and fix. Auto-commit after each RED → GREEN → REVIEW triplet, naming its feature.
- Multi-agent: replace a stuck worker with a fresh one; never retry a failing action more than twice; confirm every task in a layer is `completed` before dependent work.

## Configuration

New settings go in `appsettings.json` alone. Compose `environment`/`DockerCompose/.env` hold only secrets (placeholder in `.env`, `${VAR}` in compose) and per-deployment values (`changeme`). A tunable several hosts must agree on goes in a **shared policy file** beside its settings type in `Domain` (copy `Domain/retention.json`).

## Issues and docs

Issues and specs are markdown under `.scratch/<feature-slug>/`, not GitHub Issues (`docs/agents/issue-tracker.md`; status labels `docs/agents/triage-labels.md`). ADRs in `docs/adr/`, glossary `CONTEXT.md` (`docs/agents/domain.md`).

`.claude/rules/` holds only what the code cannot tell: contracts across files, dated decisions, outside facts. The why of one file is its own comment.
