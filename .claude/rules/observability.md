---
paths:
  - "Observability/**"
  - "Dashboard.Client/**"
  - "Infrastructure/Metrics/**"
  - "Domain/DTOs/Metrics/**"
  - "Domain/Metrics/**"
---

# Observability

## Publishing

- **`IMetricsPublisher.Publish` is fire-and-forget**; never make it a `Task` (ADR 0002). A host publishes only through `AddMetricsPublishing(serviceName)` (`MetricsRegistrationContractTests`).
- `LatencyScope` publishes on an early return too: open it after any guard.

## Households

- `MetricEvent.TenantId` null is the deployment's own. **A kit server never names its household**: the relay stamps a back-call's event with its tunnel's verified household (`BackCallGatewayTests`).
- What acts for a household carries a publisher for it (`ForHousehold`), not a household per call. A shared server's failed call is published under `CallTurn.Identity`'s household, **never one the `_meta` names** (`CallToolErrorFilterTests`). A built app's errors and background runs go under the household its own metadata names, never the page's; a run never names its person.
- Agents are keyed by `AgentId`, people by account; names and `Sender` are labels.
- **A metric family name never holds `:`**: the migration's `MetricRollups` tells pre-household keys by segment count.
- **The hub sends everybody's pushes**: the dashboard drops those not of the picked household (`MetricsHubBinder`).
- The Background page never draws run time and delay on one axis; its headline figures are the server's (`/background/summary`), never summed from the page's events.
- **Privacy**: `ScheduleExecutionEvent.Prompt` is empty for every household but the home (user's decision, 2026-11-05; unreadable counts as not the home); `MemoryJudgmentEvent.Candidate` is the home's alone.
- The speech typist's Lemonade use is never counted.

## Who reaches the dashboard

- **Only the operator**: Caddy's `forward_auth` (`?role=operator`) and `OperatorGate`, which verifies the assertion for channel `dashboard`, role `operator`; **the plain headers are never read**.
- The manifest is a web-root file, never a route (fetched with no assertion). The client's own files, fetched not as a navigation, are served signed out: an installed dashboard updates its worker signed out (`OperatorGateTests`).
- Never add a site-level `request_header -X-Ziggurat-*` strip: Caddy orders it after `forward_auth` and it blanks `copy_headers`.
- `/api/usage` takes an `owner` assertion for `AppChannels.Usage` and reads no `?household=`: the owner's household only.

## The dashboard's live connection

- `MetricsLiveConnection` alone owns being live; `ConnectionStore` alone holds status (a failed page load is not a lost connection). `MetricsRetryPolicy` never stops.
- **`MetricsCatchUp` keeps the user's group-by, metric and time choices**, and holds pushes while it runs (`HoldPushes`/`ReleaseHeldPushesAsync`): keep both ends of that pairing.
- The summary is summed from events, never the totals hash (whole days, rounded cost).

## Health tiles

- **Every service is a tile** (user, 2026-11-12): deployment servers that publish nothing are `HttpProbes` targets; household servers beat over their metrics back-call. **A household's own Lemonade box is that household's tile** (user, 2026-11-13), read from its Keys page, never the `.env`.
