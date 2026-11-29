# 03: A page's schedules and watches fire as the viewer

**What to build:** A schedule or watch a page writes runs later as the viewer. The agent signs a delegation for a page's write as it does for a person's turn, and still refuses one for an ask's call. The two are told apart by whether the call belongs to a turn: a page write belongs to no conversation, an ask's call to its app turn's. A schedule or watch a page leaves that names no delivery goes to the household's default delivery (`DeliverySettings`), never to the `apps` channel. See spec "The agent's write" and user stories 5-7 and 49.

**Blocked by:** 02

**Status:** done

- [x] `DelegatedWrites.MayBeLeftBy` (or its successor) refuses an ask's call and allows a page's write; `DelegatedWritesTests` pins both, plus a turn on another channel.
- [x] Over the wire: a page creates a schedule under the building agent; the stored schedule carries a delegation as the viewer, and its fire runs as the viewer, delivered to the default channels.
- [x] Over the wire: a page creates a home watch; it carries the delegation, and its fire with no delivery named goes to the default channels.
- [x] An app turn's (ask's) schedule or watch write is still refused, with today's message, by both the tool pipeline and the backend.

## Comments

**Done (2026-11-28).** What 04-10 build on:

- **How a page's write is told from an ask's call: an explicit field on the context, not the conversation id.**
  `ConversationContext.OutsideATurn` (optional, false when missing, written to the wire only when true) is
  set by `ConversationContext.OutsideATurnOf(agentId, person)` alone, which `ReadRegistry.CallerFor` now
  calls (conversation id `ConversationContext.NoConversation`, moved from `ReadRegistry`; still only a
  scoping label, never what decides). `DelegatedWrites.MayBeLeftBy` takes the **context**, not the identity:
  refused is a turn (`!OutsideATurn`) whose origin is the `apps` channel, i.e. an app turn (it has no topic,
  and that channel starts app turns alone). The identity could not decide it: a page's, an ask's, a check's
  ask's and the fire of a schedule a page left are all `Person(…, apps, …)`, and the last must be free to
  write schedules of its own. `SigningClientTransport` and `McpFileSystemBackend.LeavesALaterTurnRefused`
  pass the context they already held. `ToolApprovalChatClient` is unchanged (keyed on `AsksNobody`, which a
  page write never passes).
- **The delegation is signed as the viewer, `chn` `apps`**, so a fired turn's principal is
  `Principal(apps, sub, account)`. Checked: the verifier carries `chn` into the identity and decides nothing by
  it, the accounts service's schedule-delegation proof (`HouseholdProofs.DelegationAsync`) reads `tid` and
  the kind alone (so a page's cron advances in the household's zone), and in the agent only the call-token
  cache key reads an identity's channel. A future rule keyed on "identity on the apps channel" would
  misread fires.
- **Delivery**: `ConversationContext.AnswersAt` (null outside a turn, else `Origin`) is the one reading of
  "where a write naming no delivery answers". `WatchDelegation.OriginDelivery(AnswersAt)` is now used by all
  three ends — `DelegatedWrites.Of` (home and glucose watches), `HaWatchFileSystem` and
  `SugaryWatchFileSystem` (both had an inline copy of the origin rule) — so a page's watch names no
  `deliverTo` and fires to `Domain/delivery.json`'s default. Schedules never took the writer's origin and
  needed nothing. **Deploy**: Domain on both ends, so base-sdk, agent, the Home Assistant server (tenant
  kit) and Sugary ship together; an older watch server would store `["apps"]` beside a description naming
  none, and that watch would fire for nobody.
- **Pattern to teach (10)**: `/schedules/jonas/**`; a create at `/schedules/jonas/<id>` goes to its
  `schedule.json` and is delegated (the test uses that form). A watch: `/watchers/**` (create at
  `/watchers/<id>/watch.json`).
- **06 (the mock)**: a check's page write still never reaches the backend, so delegation does not arise;
  the mock must not sign one either (it changes nothing, so nothing is sent).
- **Tests**: `DelegatedWritesTests.OnlyAnAppTurnsCall_MayLeaveNoLaterTurn` (page write, ask, check's ask,
  another channel's turn, the fire of a page's schedule, no context) and
  `APagesWatchNamingNoDelivery_IsDescribedAsNamingNone`; `HaWatchesTests.Create_WithoutDeliverTo_ByACallNoTurnMakes_NamesNone`;
  `SugaryWatchFileSystemTests.AWatchACallNoTurnMakesWrites_NamesNoDelivery`; `AppWritesLaterTurnsTests`
  (new, over the wire: a page's schedule against the real scheduling server and a page's home watch
  against the real Home Assistant server, each stored with a delegation, fired as the viewer to
  `[signalr]`); `WatchDelegationTests.AnAppsAsk_SetsNoWatch_HoweverItsWriteReachesTheMount` (new; the
  schedule ask cases in `ScheduleDelegationTests` and `AppTurnAgentTests` stay green).
  `AppTurnAgentTests.AWriteNoLaterTurnActsOn_RunsInAnAsk_AsTheViewer` now also holds a **real** ask's
  context, as its mount received it, to `MayBeLeftBy` false (and the person's own turn's to true), since
  every other refusal test hand-builds the ask's context with an `apps` origin.
- **Fixture**: `Tests/Integration/Fixtures/HomeWatchServer.cs` (HA server over `FakeHomeAssistant`,
  `FireAsync(callback)` posting the rest_command's body and reading the fire off a channel connection),
  which `WatchDelegationTests` now uses instead of its own host.
- **Not shown**: a page's glucose watch over the wire (unit-pinned on both ends only); the fire's turn as a
  whole (admission is checked with `TestDelegations.AdmitAsync`, as the delegation tests do).
- Review pass D: the fire's whole turn is shown. `AppScheduleAgentFireTests` (new) writes a schedule through the
  agent's app route against the real scheduling server, fires it with that server's own
  `ScheduleDispatcherService.DispatchDueAsync` on a clock at its next run, reads the fire off a real
  `McpChannelConnection` to the scheduling channel, and runs it through `ChatMonitor` on the real factory against
  `FakeOpenRouter`: the conversation is created on `signalr` (the delivery default) for the viewer's account, Jonas
  answers it, and nothing goes back to the scheduling channel. The same class has an ask's model write the same
  schedule against the same server: refused as a call nobody may approve, nothing stored. Each was seen red: no
  delegation signed for a write outside a turn (the turn acts for nobody), the approval client's refusal off (the
  mount proxy's envelope answers instead), and both layers off (the schedule is created). No defect found.
