---
paths:
  - "Observability/**"
  - "Dashboard.Client/**"
  - "Infrastructure/Metrics/**"
  - "Domain/DTOs/Metrics/**"
  - "Domain/Metrics/**"
---

# Observability

- **`IMetricsPublisher.Publish` is fire-and-forget**; never make it a `Task` (ADR 0002).
- `LatencyScope` publishes on an early return too: open it after any guard.

## Households

- `MetricEvent.TenantId` null is the deployment's own. **A kit server never names its household**: the relay stamps its tunnel's. A shared server's event goes under the verified identity's, **never one the `_meta` or a page names**.
- What acts for a household carries a publisher for it (`ForHousehold`), not a household per call.
- Agents are keyed by `AgentId`, people by account; names and `Sender` are labels. A metric family name never holds `:`.
- **Privacy**: a schedule's prompt is empty for every household but the home (user's decision, 2026-11-05; unreadable counts as not the home); `MemoryJudgmentEvent.Candidate` is the home's alone.
- **The hub sends everybody's pushes**: the dashboard drops those not of the picked household (`MetricsHubBinder`).

## Who reaches the dashboard

- **Only the operator**, by the assertion for channel `dashboard`; the plain headers are never read, nor stripped site-level (`accounts.md`, "The session check").
- The manifest and the client's own files are served signed out: an installed dashboard updates its worker signed out.
- `/api/usage` takes an `owner` assertion for `AppChannels.Usage` and reads no `?household=`.

## The dashboard

- `MetricsLiveConnection` alone owns being live; `ConnectionStore` alone holds status (a failed page load is not a lost connection).
- **`MetricsCatchUp` keeps the user's group-by, metric and time choices**, and holds pushes while it runs.
- Headline figures are the server's, never summed from the page's events; the summary is summed from events, never the totals hash (whole days, rounded cost).
- **Every service is a health tile** (user's decision, 2026-11-12); a household's own Lemonade box is that household's, read from its Keys page (user's decision, 2026-11-13).
