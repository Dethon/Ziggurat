---
paths:
  - "Domain/**/*.cs"
---

# Domain Layer

- No framework types (HttpClient, DbContext); project references enforce the rest.
- **No registry**: a store, table or cache that outlives one operation and is found by key is Infrastructure's. The only carve-outs are `Domain/Channels/ChannelInbox.cs` and `Domain/Skills/SkillPreloadPending.cs`. Operation-scoped state lives on the operation's object (`LatencyScope`, `VfsCall`).
- `Domain/Security/{Signing,Sealing}` live here because `Mcp.Hosting`, Observability and the accounts service reach nothing lower. The sealing envelope is every sealed record at rest: changing it changes them all.
- **The wall clock is not an order**: order by sequence. The VM clock stepped back 1.3 s between a reply and its reroll and misordered versions; two hosts' timestamps are never compared for order.
