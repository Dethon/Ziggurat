---
paths:
  - "Tests/**/*.cs"
---

# Testing

- Prefer testcontainers over mocks. A `RedisStackMemoryStore` takes `MemorySearchFixture` (RediSearch indexes database 0 only).

## Paid calls

**A bare `dotnet test` pays only for the two canaries** (`Tests/Canary/`). Every other model is `FakeOpenRouter`, answering by `FakeModelReplies` rules: a pure function of the request, never a queue (every collection shares it). A new need is a new rule with a `FakeModelRepliesTests` case, never a real model; a real model's judgment is probed in `Tests/Eval/ModelChecks/`. `PaidCallsConformanceTests` fails any test outside Canary/Eval/Smoke that reads user secrets.

## Waiting

**The suite runs at full width; a test that fails under load is a defect, never a flake.** Wait for the thing, never for a while.
- `Eventually.Until` for state; an absence waits out `Eventually.Settle()`.
- Never advance a `FakeTimeProvider` past a timer not yet created: take an `ArmedClock`, wait for the timer by the exact span the code passes, advance through `ArmedClock` (a bare `FakeTimeProvider.Advance` fires nothing while another thread reads the clock). A `PeriodicTimer` is not armed per tick: step an interval at a time.
- Give a short `healthCheckInterval` a `healthCheckTimeout`; a tunnelled server is ready at `TunnelledServer.IsAdmitted`, not at registration.
- Batch concurrent ops on the shared multiplexer.
- A claim inside the code's real-time window uses `LatencyBudget.HoldsOnceAsync`; with no wire signal for a phase's end, expose the state (`WakeArbiter.IsDeciding`) rather than sleep a margin.
- An unreachable address is `DeadEnd.Url(...)` (WSL drops `127.0.0.1:1` instead of refusing).
- A run slower by a round number is waiting out a timeout, not load.
- **A server or listener a test starts takes its port from `TestPort`, bound once** (`StartWebAsync`, `Listen`), never port 0: WSL's mirrored networking tells Windows of each bind one at a time, five times slower for a port the kernel chose. A connected pair is `LoopbackPair`.
- A server hosted in the test process keeps its files in `ServerDirectory.New(kind)` (memory, so no commit waits on the shared disk); never a directory a container mounts.
- A class past ten seconds is a chain: name it in `HeavyFirstCollectionOrderer` or split it.

## Skips

- **A fixture skips for what the machine lacks** (no Docker, models never provisioned), **never for what went wrong**: a container that has its image and data and does not start fails its tests, with its output (`StartOrSayWhyAsync`). The Lemonade fixture alone starts again, without the card, when Docker itself refuses the card it lists; `TheCard_IsHandedOver_WhereDockerListsIt` then skips with Docker's words.

## Shared machine

- Bind mounts come from `HostMountDirectory.Claim(name)`. Machine-wide names (images, temp locks) carry the process: a second suite may run beside this one.

## E2E Tests

- WebChat pages open with `CreateSignedInPageAsync(fixture.NextUserIndex(), …)` at `localhost` (passkeys' relying party cannot be an IP). A second person beside one is `fixture.ContextOfAsync`, never a hand-made context: the service worker is allowed only where a test is about it (`withServiceWorker`), since it fetches and hashes the whole app again. A test changing a household's people (role, sees-all, disabled) uses `PersonElsewhereAsync`: the change renews every open page of that household.
- A case that needs only a conversation on a page runs on the collection's `StandingPage.RunAsync`, not a page of its own; the admin area is entered by a full load.
- `NextUserIndex()` restarts each run and conversations outlive the stack: tag what a run creates with a per-run id early in the text, or an older row matches too.
- Clicks go through `ClickThroughApprovalsAsync`: a sibling's approval overlay can cover the page at any moment. A CDP drag stamps its own frames (flick velocity reads event timestamps).
- A rejected approval ends a turn with no text: wait for the turn (`WaitForTurnKeptAsync`), not words.
- **A WebChat page loaded again first paints a picture of its last screen** (`#last-screen`), in which every selector of the app's matches: wait `AppOnScreenAsync` (`SelectAgentAsync` and `DrawnFromTheHubAsync` do) before reading or pressing anything. A page at rest for a second has kept its screen, so every reload of a conversation paints one: reload with `ReloadWebChatAsync`.
- **A WebChat page loaded again opens on the device's copy of its last conversation** (as old as its last write), then draws the hub's over it, groups closed: wait `QueueE2E.DrawnFromTheHubAsync` (`OpenTopicPastTheOverlayAsync` does; the page says whose copy it draws in `data-from`) before opening or asserting on anything in it.
- The boot gets its own wait (`PageHistory.ExplainingAsync`). A fill is read back (a control disabled mid-fill swallows it). A failed `Expect` is a `PlaywrightException`, never `TimeoutException`.
