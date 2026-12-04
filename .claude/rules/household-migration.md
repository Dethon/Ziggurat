---
paths:
  - "HouseholdMigration/**"
  - "Tests/Integration/Migration/**"
  - "Accounts/People/HouseholdImporter.cs"
  - "Accounts/Internal/HouseholdImportApi.cs"
---

# The household migration

A one-shot console (`HouseholdMigrationCommand`, spec `.scratch/accounts/spec.md`, "Migration"); its compose service sits under the `migrate` profile so no `up` starts it. Steps are `HouseholdMigration/Steps/`, each file's header saying what it moves.

- **Rerunnable**: a step moves only what is still under an old name, so a second run prints "Nothing changed". `--dry-run` writes nothing anywhere (the accounts import rolls its transaction back).
- `PeopleFile`'s shape and `scripts/upgrade/people-draft.sh` change together. `oldNames` exists because Redis keys are case-sensitive.
- **The accounts import is one transaction, all or nothing**, admitting only `CALLERS__household-migration` (it can make the operator and mint their link); compose's `HOUSEHOLD_MIGRATION_SECRET` stays empty except for the run. Roles only go up. A passkey link is minted only for a person this run created.
- Go through the store's own code where one exists; spell a key shape only to read or delete an old one.
- **A new key shape puts `@` after the store's prefix** (`schedule@`, `push:space@`, `topic@`, `topics@`, `topicdoc@`) so the old-shape patterns never match a household's key; a store changing its shape keeps the `@`.
- Schedules are stamped with `keepTtl` and `When.Exists`, so a one-shot that fired meanwhile is not brought back.
- Only a topic with neither owner nor household is old: a Telegram group's review copy is ownerless on purpose.
- Metric roll-ups are **merged, never renamed over** (the deploy's day exists in both shapes), deleted in a transaction conditioned on the old key, so a rerun counts no day twice.
- `--home-keys` comes on stdin or a path, never the command line; it holds no OpenRouter key (the home pays with the deployment's), and a problem is exit 2 naming no value.
- **No `appsettings.json`**: the Sugary server's arrives by project reference, and a second is a publish conflict.
- The voice channel and the TSE extractor read `/voices` at start: restart both after the run.

## Tests

- **A new step must give `SeedTheHomeAsync` something to move, and belongs in the smoke tier's checks** (`scripts/smoke-stack.sh up` runs the migration).
- Results are read the way the channels read them, never by raw key; old-shape data is seeded as its store wrote it. Redis is the class's own (`HouseholdMigrationRedisFixture`), never a shared search pool.

## The home's state move (`move-home-state`)

- `DUMP`/`RESTORE` with the TTL, so the kit's `LOGINS__STATEKEY` must be the deployment's. It never overwrites (a key the kit holds is newer); only the download index merges.
- `HOMESTATE__FROM` is given on the run's command line: the kit's files hold no deployment secret.
