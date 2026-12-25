---
paths:
  - "Tests/**/*.cs"
---

# Testing

- Prefer testcontainers over mocks. A `RedisStackMemoryStore` takes `MemorySearchFixture` (RediSearch indexes database 0 only). Batch concurrent ops on the shared multiplexer.
- **A bare `dotnet test` pays only for the two canaries.** Every other model is `FakeOpenRouter`, answering by `FakeModelReplies` rules: a pure function of the request, never a queue. A real model's judgment is probed in `Tests/Eval/ModelChecks/`.
- **A fixture skips for what the machine lacks** (no Docker, no models), **never for what went wrong**.
- Bind mounts come from `HostMountDirectory.Claim(name)`. Machine-wide names (images, temp locks) carry the process: a second suite may run beside this one.

## Waiting

**The suite runs at full width; a test that fails under load is a defect, never a flake.** Wait for the thing, never for a while.

- `Eventually.Until` for state; an absence waits out `Eventually.Settle()`; a claim inside the code's real-time window uses `LatencyBudget.HoldsOnceAsync`. With no signal for a phase's end, expose the state rather than sleep a margin.
- Never advance a `FakeTimeProvider` past a timer not yet created: take an `ArmedClock`, wait for the timer by the exact span the code passes, advance through it. A `PeriodicTimer` is stepped an interval at a time.
- Give a short `healthCheckInterval` a `healthCheckTimeout`; a tunnelled server is ready at `TunnelledServer.IsAdmitted`, not at registration.
- An unreachable address is `DeadEnd.Url(...)` (WSL drops `127.0.0.1:1` instead of refusing).
- **A server or listener takes its port from `TestPort`, never port 0** (WSL tells Windows of each bind, five times slower for port 0); a connected pair is `LoopbackPair`. An in-process server's files go in `ServerDirectory.New(kind)`, never a directory a container mounts.
- A run slower by a round number is waiting out a timeout, not load. A class past ten seconds is a chain: name it in `HeavyFirstCollectionOrderer` or split it.

## E2E Tests

- WebChat pages open with `CreateSignedInPageAsync(fixture.NextUserIndex(), …)` at `localhost`; a second person is `fixture.ContextOfAsync`, never a hand-made context. Changing a household's people uses `PersonElsewhereAsync`: it renews every open page of that household.
- A case that needs only a conversation on a page runs on the collection's `StandingPage.RunAsync`.
- Conversations outlive the stack: tag what a run creates with a per-run id early in the text.
- Clicks go through `ClickThroughApprovalsAsync`: a sibling's approval overlay can cover the page at any moment. A rejected approval ends a turn with no text: wait `WaitForTurnKeptAsync`, not words.
- **A WebChat page loaded again first paints a picture of its last screen, then the device's copy of its last conversation, then the hub's**: reload with `ReloadWebChatAsync`, wait `AppOnScreenAsync` before pressing anything and `QueueE2E.DrawnFromTheHubAsync` before asserting on a conversation.
- A fill is read back (a control disabled mid-fill swallows it). A failed `Expect` is a `PlaywrightException`, never `TimeoutException`.
