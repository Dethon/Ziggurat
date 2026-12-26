---
paths:
  - "Infrastructure/Memory/**"
  - "Domain/Tools/Memory/**"
  - "Domain/Memory/**"
  - "Domain/Contracts/IMemory*.cs"
  - "Domain/Prompts/MemoryPrompts.cs"
  - "Domain/Prompts/Sections/memory.md"
  - "Agent/Modules/MemoryModule.cs"
---

# Memory

- **Keyed by the turn principal's `Account.UserId`, never `Sender`; no account, no memory.** Read per call, never from `FeatureConfig.UserId`.
- A fire recalls as its writer but is never extracted from. Dreaming and extraction skip a suspended household and a disabled member.
- Extracted only once the turn worked, never from a reroll or Continue.
- **Never extracted: a Lemonade turn (ADR 0042), one-way on purpose: recall is not skipped, do not make it symmetric.** A built app's ask is neither recalled nor extracted.
- **Recall embeds the window as a query (`QueryInstruction`); stored memories, merge and forget stay bare.** The floor (`Memory:Recall:MinSimilarity`) and the instruction were measured together (2026-10-26): change either, re-measure; the floor stays (user's decision).
- **A candidate is stored whatever is already remembered** (user's decision, 2026-12-26): on this model a correction measures closer to what it corrects than a repeat does, so no bar drops one and keeps the other. Repeats wait for the night's merge.
- **Embeddings are local with no hosted fallback** (ADR 0019).
- **Every memory model call is a side request (`SideRequests`)**: on its household's key, billed to the person, a refused key told to the owner. An answer that cannot be read is a failure, never an empty answer: an empty profile was saved over the person's own.
- **Each Jev judgment fails toward what happens without it.** Its bars (`Memory:Judgments`) are re-measured by `MemoryJudgeJevTests` on synthetic sets, **never a production conversation**. A candidate's text is published for the home alone.
- Clusters are chunked only when the judge is enabled: without Jev it makes split duplicates unmergeable every night.
