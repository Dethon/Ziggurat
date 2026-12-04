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

## Whose memory

- **Keyed by the turn principal's `Account.UserId`, never `Sender`.** `memory_forget` reads the account of the turn in flight per call, never `FeatureConfig.UserId`.
- **No account, no memory**: no fallback to a sender or shared bucket; a guest reaches nobody's.
- A fire (`OriginKind`) recalls as its writer but is never extracted from.
- Dreaming and extraction skip a suspended household and a disabled member.

## Extraction and recall

- Extracted only once the turn worked, never from a reroll or Continue. The `MemoryAnchor` holds only because recall runs before the turn is persisted.
- **Recall embeds the window as a query (`QueryInstruction`); stored memories, dedup, merge and forget stay bare.** The floor (`Memory:Recall:MinSimilarity`, 0.40) is on raw cosine, never `Relevance`; instruction and floor were measured together (2026-10-26) — change either, re-measure; the floor stays (user's decision).
- **Never extracted: a Lemonade turn (ADR 0042), one-way on purpose — recall is not skipped, do not make it symmetric; a built app's ask, neither recalled nor extracted.**
- **Embeddings are local with no hosted fallback** (ADR 0019). `MemoryIndexVerification` checks the dimension at startup because recall's catch-all would swallow a lazy check.
- Every memory model call is paid on its household's key.

## Jev judgments

- **Each fails toward what happens without it.** Bars in `Memory:Judgments` (`Agent/appsettings.json` alone) were measured by `.scratch/jev-memory-judgments/probe/`; `MemoryJudgeJevTests` re-measures on synthetic sets, **never a production conversation**.
- A candidate's text is published for the home alone (`MemoryJudgmentContext.ShowsContent`).
- A merge's sources must sit in one `Consolidation.MergeableGroups` group; a blank `Merge` is refused.
- Clusters are chunked only when the judge is enabled: chunking without Jev made split duplicates unmergeable every night.
