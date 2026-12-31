# One table engine for every server

Status: done
Blocked by: none

## What

The engine that answers SQL over Sugary's tables moves to a project of its own (`Mcp.Tables`), with the held snapshots a rendered table
is read through, so a second server can use both. A prefactor: nobody sees a difference.

## Done when

- [x] Sugary's queries, Parquet reads and refusals answer as before, with its tests unchanged but for where the engine
      is named.
- [x] The engine still trusts a statement with nothing: no files, no extensions, a time bound, a database thrown away
      after.
- [x] Sugary's image still builds and holds what the engine needs; no other server's image grows.
