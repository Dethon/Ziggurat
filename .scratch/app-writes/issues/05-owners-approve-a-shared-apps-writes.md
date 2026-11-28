# 05: Owners approve a shared app's writes

**What to build:** An owner sees and approves an app space's writes as they do its reads, origins and ask servers. While shared, the published origin grants every viewer, its author too, only the served manifest's writes `Within` the approval. A pattern is covered only by the same pattern, as written. `./publish` names the writes beyond the approval among what waits on an owner. See spec "The grant".

**Blocked by:** 01

**Status:** ready-for-agent

- [ ] `AppReach` gains `Writes`: `Of`, `Within`, `Beyond`, equality and `Problems` (judged by the manifest's pattern rule); `AppReachTests` cover exact-string coverage.
- [ ] The household's `spaces` section stores approved `writes`; the strict reader accepts it; a save of two owners merges per item.
- [ ] The owners' spaces page lists an app's writes with its other reach, shows what a publish asks beyond the approval, and approves on save (`HouseholdSpacesAdminTests`).
- [ ] On a shared app's published origin, a write `Beyond` the approval is `permission_denied` naming an owner's approval; one `Within` runs.
- [ ] `./publish` of an app space with unapproved writes says what waits on an owner, and the publish stands.
- [ ] The rollback caveat (older strict readers refuse the field) is recorded in the deploy notes.
