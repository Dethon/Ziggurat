# One table engine for every server

Status: ready-for-agent
Blocked by: none

## What

The engine that answers SQL over Sugary's tables moves to the shared infrastructure, with the held snapshots a rendered table
is read through, so a second server can use both. A prefactor: nobody sees a difference.

## Done when

- [ ] Sugary's queries, Parquet reads and refusals answer as before, with its tests unchanged but for where the engine
      is named.
- [ ] The engine still trusts a statement with nothing: no files, no extensions, a time bound, a database thrown away
      after.
- [ ] Sugary's image still builds and holds what the engine needs; no other server's image grows.
