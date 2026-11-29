# 05: Owners approve a shared app's writes

**What to build:** An owner sees and approves an app space's writes as they do its reads, origins and ask servers. While shared, the published origin grants every viewer, its author too, only the served manifest's writes `Within` the approval. A pattern is covered only by the same pattern, as written. `./publish` names the writes beyond the approval among what waits on an owner. See spec "The grant".

**Blocked by:** 01

**Status:** done

- [x] `AppReach` gains `Writes`: `Of`, `Within`, `Beyond`, equality and `Problems` (judged by the manifest's pattern rule); `AppReachTests` cover exact-string coverage.
- [x] The household's `spaces` section stores approved `writes`; the strict reader accepts it; a save of two owners merges per item.
- [x] The owners' spaces page lists an app's writes with its other reach, shows what a publish asks beyond the approval, and approves on save (`HouseholdSpacesAdminTests`).
- [x] On a shared app's published origin, a write `Beyond` the approval is `permission_denied` naming an owner's approval; one `Within` runs.
- [x] `./publish` of an app space with unapproved writes says what waits on an owner, and the publish stands.
- [x] The rollback caveat (older strict readers refuse the field) is recorded in the deploy notes.

## Comments

**Done (2026-11-28).** What 06-10 build on:

- **`AppReach.Writes`** (write patterns as `AppManifest.Writes` spells them): `Of`, `Within`, `Beyond`, `IsEmpty`,
  `Equals`/`GetHashCode` and `Problems` cover it. Coverage is **exact-string**, like every other entry: an approved
  pattern covers only the same pattern as written (`/ha/light.kitchen/turn_on` approves no `/ha/light.*/turn_on`,
  `/notes/**` no `/notes/lists/**`, and case counts). `Problems` judges approved patterns by
  `AppManifest.IsWritePattern`, worded `space <slug>'s approved writes: '<p>' is no write pattern: <WritePatternRule>`.
- **Section**: `approved.writes` is additive, no schema step (as `asks` was): a section saved without it reads as
  no writes approved, so every space shared before this ticket writes nothing until an owner approves (fail
  closed, intended; `AppsWritesTests.ASharedAppWhoseApprovalNamesNoWrites_WritesNothingOnItsPublishedOrigin`).
  **Rollback caveat (deploy notes)**: `SectionSchema.Json` writes empty lists, so once any spaces save runs on
  this code every app space's `approved` carries `"writes"` (`[]` too, pinned in `HouseholdSpacesProblemsTests`),
  which the previous accounts build's strict section reader refuses; rolling back accounts needs `writes`
  removed from the `spaces` section (`get-household-config` / `set-household-config`) or the accounts backup
  restored, as for `apps` and `asks`. Only accounts reads the section strictly: the `spaces` view's readers
  (`HouseholdConfigurationClient`: agent, hub, apps server) and the listing's (`HouseholdAppsClient`) read
  `JsonSerializerOptions.Web`, so an older one ignores `writes` (an older apps server still grants a shared
  app no writes), and an older apps server's listing reads as asking none.
- **Listing**: `PublishedApp.Writes` and `AdminSpaceApp.Writes` are init properties outside the positional
  constructor (default none), and both `Reach`es include them, so `SpaceDrafts.Share`/`SpaceDraft.Approve`
  and `HouseholdSpacesAdmin.Approved` (capped `Within` what the app asks now, in the app's order, merged per
  field inside `approved`) took writes with no change of their own.
- **Origin**: `AppPages.Granted` narrows `Writes` `Within` the approval (the `Writes = []` stopgap is gone),
  so `AppReadScope.Writes` on a shared published origin is the served manifest's approved patterns, for every
  viewer, its author too; the preview keeps the tree's whole manifest. `AppWrite`'s uncovered refusal now
  hints that a pattern beyond what an owner approved, as written, waits on an owner on the spaces page.
- **The author fallback now covers writes** (unchanged rule): spaces unreadable or refused, the author's
  published origin is granted its whole manifest, writes included. No escalation — the author's preview
  already writes under the tree's whole manifest, as them — but a fallback written for reads ("their own data
  only") now also lets the author's own published page write as the author.
- **Publish**: the waits-on-an-owner sentence names `writing <pattern>`; the could-not-be-checked one says
  "reads, talks to, asks with and writes".
- **UI** (`AppSharedFacts`): "Writes ..." / "Approved to write ..." ("nothing of the household" when none),
  and, when the app writes anything, "Each write pattern is approved only as written. Where one covers a
  folder, removing or moving that folder takes everything inside it." (ticket 02's covered-directory rule);
  the pending sentence gains "write X". No bUnit, so pinned through `SpaceDraftsTests` and the admin seam.
- **Skill**: two stale sentences fixed in place ("A shared app writes nothing yet" dropped; an app space is
  granted the write patterns an owner approved, as written); snapshot regenerated, budget unchanged. Ticket 10
  still rewrites the section.
- **Tests**: `AppReachTests` (exact-string coverage both ways and by case, an approval naming none grants none, `Of`, empty/equality, problems),
  `HouseholdSpacesProblemsTests` (round trip, an old section reads none, a wildcard mount refused),
  `AppsPublishedListingTests.AnAppsListing_NamesThePathsItWrites_AsItsServedCommitDoes`,
  `HouseholdSpacesAdminTests.ApprovedWrites_AreWhatThePageSent_CappedAtWhatTheAppAsks_AndMergedWithAnotherOwnersApproval`,
  `AppsWritesTests.ASharedApp_WritesOnlyWhatAnOwnerApproved_OnItsPublishedOrigin_ForEveryViewer` (replaces the
  stopgap's test: a run beyond the approval refused for Him and Her naming the granted patterns and an owner's
  approval, a create within it runs, the preview still writes, approving the pattern itself grants the run;
  `ASharedAppWhoseApprovalNamesNoWrites_WritesNothingOnItsPublishedOrigin` keeps the fail-closed case),
  `AppsSpacesTests.PublishingASharedAppThatWritesBeyondItsApproval_NamesTheWritesThatWaitOnAnOwner`,
  `SpaceDraftsTests.ThePathsAnAppWrites_AreApprovedWithTheRestOfWhatItAsks`.
- Review pass C: **the author fallback no longer covers writes** (story 17: writes need the approval). Spaces
  unreadable or refused, the author's published origin still opens under its whole manifest for reads, connect and
  asks, but `Access.Open.WritesWithheld` serves it no write patterns and `AppPages.CallAsync` answers each write
  itself, never forwarded: 503 `transient_dependency` (unreadable) or 422 `permission_denied` (refused, or no
  assertion to read the spaces on). The preview reads no spaces and writes as before.
  `AppsWritesTests.AnApprovalThatCannotBeRead_GrantsTheAuthorsPublishedOriginNoWrites`.

**Smoke pass 23 fixes (2026-11-29), D4.** The spaces page's lede said an app space reads and talks "to no more than an
owner approved", nothing of writes; it now says "reading, writing and talking to no more than an owner approved"
(copy only, no icon). Test: `HouseholdSpacesE2ETests.AnOwner_AddsASpace_FindsItInTheChat_EditsIt_AndRemovesIt` asserts
the lede, red first.
