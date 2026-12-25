---
paths:
  - "Domain/Prompts/**"
  - "Tests/Unit/Domain/Prompts/**"
  - "Tests/Snapshots/**"
  - "McpServer*/McpPrompts/**"
---

# Prompts

- **Section order is `PromptPriority`, never a call site**; later wins. The date sits after every static section (the provider's cache keys on a byte prefix).
- **Behaviour belongs in a section, never in `customInstructions`.**
- A served section reaches every agent dialling its server unless it names a `PromptAudience`.
- Over budget is logged, never thrown: a server growing its prompt must not take an agent down.
- Sections, skills and agent templates are documents (ADR 0031; format in `PromptDocument`'s comment): every sentence lives there, and the host picks a part rather than writing a conditional.
- Code declares a claim by spelling its quoted id; an id the words merely mention is not a declaration (`ChangeScope`).
- `nabu` speaks the household's language, never a pinned one.
- Snapshots: `UPDATE_PROMPT_SNAPSHOTS=1 dotnet test`, then **read the diff**.

## Skills (`CONTEXT.md` § Prompt, ADR 0039)

- **A preload is sent as one unstored user-role note ahead of the request** (`SkillPreloadNote`), never `developer`/`system` (OpenRouter hoists it, moving the cached prefix). Its wording was measured: a change is a new measurement on every model.
- **The description has two readers and one text**: Jev judges it verbatim, so fix a red trigger claim there.
- **Timing decides what moves, never subject**: a rule needed before choosing stays in the base prompt; one needed while doing moves to a skill. Below about 500 tokens a skill costs more than it sheds.
- Red for a skill claim is shown with the body's prose deleted and the description intact; the commit notes which demonstration it made.
