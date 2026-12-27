---
paths:
  - "McpServerScheduling/**"
  - "Domain/Tools/Scheduling/**"
  - "Domain/Channels/FirePlanning.cs"
  - "Domain/Prompts/Scheduling*.cs"
  - "Domain/Prompts/Sections/scheduling_prompt.md"
  - "Domain/Prompts/Skills/scheduling.md"
  - "Domain/DTOs/Schedule.cs"
---

# Scheduling

- **A schedule is its household's**, from the call's verified identity; a call acting for nobody sees and writes nothing. The agents it sees are the household's, never the registered catalogue.
- **A fire runs as whoever last wrote the schedule, on the agent's delegation** (`delegations.md`). `CreatedBy` and the JSON's `userId` are never evidence.
- `scheduling_prompt` and the skill name no agent and no zone: both are cached for every household.
- A fire whose household accounts cannot answer stays due for the next tick, never advanced on a guessed clock.
- A create or edit states the next run with day, date and zone: told only "created", a model named the wrong day.
- **Gate-on-live is load-bearing**: a schedule is deleted or advanced only when the emit reports a live subscriber; nothing is buffered.
- **A schedule is written only over what was read** (`ReplaceAsync`), and a fire holds it until settled (`TryBeginFireAsync`): written back blind, a time that fired comes due again.
- **The fire report rides beside the prompt, never in it** (the delegation signs the prompt): without it 4 fires in 10 said nothing could reach the person.
