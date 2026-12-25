---
paths:
  - "Domain/**/*.cs"
---

# Domain layer

- No framework types (HttpClient, DbContext).
- **No registry**: a store or cache that outlives one operation and is found by key is Infrastructure's (carve-outs: `ChannelInbox`, `SkillPreloadPending`).
- `Domain/Security/{Signing,Sealing}` live here because `Mcp.Hosting` and accounts reach nothing lower. The sealing envelope is every sealed record at rest: changing it changes them all.
- **The wall clock is not an order**: order by sequence. The VM's clock steps back, and two hosts' timestamps are never compared for order.
