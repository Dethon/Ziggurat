---
paths:
  - "HouseholdMigration/**"
  - "Tests/Integration/Migration/**"
  - "Accounts/People/HouseholdImporter.cs"
  - "Accounts/Internal/HouseholdImportApi.cs"
---

# The household migration

A one-shot console under compose's `migrate` profile.

- **Rerunnable**: a step moves only what is still under an old name. `--dry-run` writes nothing anywhere.
- `PeopleFile`'s shape and `scripts/upgrade/people-draft.sh` change together.
- **The accounts import is one transaction**; it can make the operator, so `HOUSEHOLD_MIGRATION_SECRET` stays empty except for the run.
- Go through the store's own code where one exists; spell a key shape only to read or delete an old one.
- **A new key shape puts `@` after the store's prefix** (`schedule@`, `topic@`) so the old-shape patterns never match a household's key; a store changing its shape keeps the `@`.
- Only a topic with neither owner nor household is old: a Telegram group's review copy is ownerless on purpose.
- Metric roll-ups are **merged, never renamed over** (the deploy's day exists in both shapes).
- No `appsettings.json`: the Sugary server's arrives by project reference, and a second is a publish conflict.
- The voice channel and the TSE extractor read `/voices` at start: restart both after the run.
- `move-home-state` never overwrites (a key the kit holds is newer); the kit's `LOGINS__STATEKEY` must be the deployment's.
- Tests: a new step gives `SeedTheHomeAsync` something to move and joins the smoke tier's checks. Results are read the way the channels read them, never by raw key.
