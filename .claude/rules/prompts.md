---
paths:
  - "Domain/Prompts/**"
  - "Tests/Unit/Domain/Prompts/**"
  - "Tests/Snapshots/**"
  - "McpServer*/McpPrompts/**"
---

# Prompts

- **Every section is declared in `PromptManifest`; order is `PromptPriority`, never a call site.** Later wins. The date sits after every static section (the provider's cache keys on a byte prefix).
- **Behaviour belongs in a section, never in `customInstructions`.**
- A served section reaches every agent dialling its server unless it names an audience (`PromptAudience`).
- **Over budget is logged, never thrown at runtime**: a server growing its prompt must not take an agent down.

## Documents

- Sections, skills and agent templates are documents under `Domain/Prompts/{Sections,Skills,Agents}/` (ADR 0031; format in `PromptDocument`'s comment), embedded in Domain: the words are code, not a host-overridable policy.
- No conditional in a document: the host picks a part. Lists and item formats stay in code, every sentence in a document.
- Code declares a claim by spelling its quoted id; an id the words merely mention is not a declaration (`ChangeScope`).
- Skills live in Domain, not beside their server (ADR 0039). A model sees skills in server registration order.
- A household gives a template only its id, name and custom instructions. `nabu`: no household starts with it; it speaks the household's language, never a pinned one.

## Skills (`CONTEXT.md` § Prompt, ADR 0039)

- **A preload is recorded as a `load_skill` pair and sent as one user-role note ahead of the request** (`SkillPreloadNote`): the note is never stored, never a host-made assistant call, never `developer`/`system` (OpenRouter hoists it, moving the cached prefix). The wording was measured: changing it is a new measurement on every model.
- A turn to the Lemonade chat host asks Jev nothing.
- **The description has two readers and one text**: Jev judges it verbatim; fix a red trigger claim there, never in a second criteria text.
- **Timing decides what moves, never subject**: a rule needed before choosing stays in the base prompt; one needed while doing moves to a skill. Below about 500 tokens a skill costs more than it sheds.
- Red for a skill claim is shown with the body's prose deleted and the description intact; the commit notes which demonstration it made.
- A channel's sections reach whichever agent serves that channel: voice rules never reach a chat turn.

## Snapshots

`Tests/Snapshots/prompt.*.txt` and `skill.*.md`: regenerate with `UPDATE_PROMPT_SNAPSHOTS=1 dotnet test` and **read the diff**.
