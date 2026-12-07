# Ziggurat

AI agent via Telegram/WebChat/MessageBus using .NET 11, MCP, and OpenRouter LLMs.

- **Rust crates** `satellite/`, `speech-typist/`, `sandbox-runtime/` are standalone: no shared build with each other or the .NET solution, no root `Cargo.toml` (they pin different targets). Read the crate's own `CLAUDE.md` first. They pin the **same toolchain** — an editor runs one proc-macro server, and diverging toolchains break serde derives in the editor only. A new crate goes in `linkedProjects` of `.vscode/settings.json` and `.zed/settings.json`.
- **Every server is a container except `McpServerOutpost/`** — it runs on someone's own machine, configured by flags; contract in `.claude/rules/outpost.md`.

## Build & test

- Just `dotnet test`: integration/E2E fixtures start their own containers (needs Docker); `PLAYWRIGHT_HEADLESS=false` to watch. Only the two `Tests/Canary/` tests spend money; everything else uses `FakeOpenRouter` (`.claude/rules/testing.md`).
- Smoke, eval, research and Sugary tiers spend real calls: run only when asked, via the `test-tiers` skill. The smoke stack runs on 127.0.0.1 under the deployment's hostnames — never point it at the deployment's host.
- The pre-commit hook re-stages formatted `.cs` files **whole**: hunk staging does not survive; make the working tree match the commit.
- The hook also prints naming warnings (`IDE1006`) without failing the commit: rename and commit again before moving on.
- Red-Green-Refactor for every feature and fix. Auto-commit after each RED → GREEN → REVIEW triplet, naming its feature.
- Multi-agent: replace a stuck worker with a fresh one; never retry a failing action more than twice; confirm every task in a layer is `completed` before dependent work.

## Configuration

New settings go in `appsettings.json` alone. Compose `environment`/`DockerCompose/.env` hold only secrets (placeholder in `.env`, `${VAR}` in compose) and per-deployment values (`changeme` placeholder). A tunable several hosts must agree on goes in a **shared policy file** beside its settings type in `Domain` (copy `Domain/retention.json`). Update the right place in the same change as the code that reads it.

## Issues and docs

Issues/specs are markdown under `.scratch/<feature-slug>/`, not GitHub Issues (`docs/agents/issue-tracker.md`; status labels `docs/agents/triage-labels.md`). ADRs in `docs/adr/`, glossary `CONTEXT.md` created lazily (`docs/agents/domain.md`).
