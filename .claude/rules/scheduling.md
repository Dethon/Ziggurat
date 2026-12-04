---
paths:
  - "McpServerScheduling/**"
  - "Domain/Tools/Scheduling/**"
  - "Domain/Prompts/SchedulingPrompt.cs"
  - "Domain/Prompts/Sections/scheduling_prompt.md"
  - "Domain/Prompts/SchedulingSkill.cs"
  - "Domain/Prompts/Skills/scheduling.md"
  - "Domain/DTOs/Schedule.cs"
---

# Scheduling

## Whose schedule

- **A schedule is its household's**: keys are `schedule@{tenantId}:{id}` / `schedules@{tenantId}`; a store that changes shape keeps the `@` (the household migration's patterns rely on it). The household is the call's verified identity's; a call acting for nobody sees and writes nothing.
- **A fire runs as whoever last wrote the schedule, on the agent's delegation** (`.claude/rules/delegations.md`, "Deferred turns"); a write with no delegation clears it. `CreatedBy` is the writer, never whom a fire acts for. The JSON's `userId` is the model's and never evidence.
- **The agents a call sees are its household's** (`ICallHousehold.AgentNamesAsync`), never the registered catalogue, which is the home's.
- `scheduling_prompt` and the skill name no agent and no zone: both are served per session and cached for every household (an earlier agent list and zone were the home's, shown to everybody).

## Time

- Times read in the household's zone. A fire proves its household by the schedule's own delegation; one whose household the accounts service cannot answer stays due for the next tick, never advanced on a guessed clock.
- A create or edit states the next run with day, date and zone: told only "created" at 01:09 on a Tuesday, a model put a weekday 08:15's first run tomorrow.

## Fires

- **Gate-on-live is load-bearing**: a schedule is deleted or advanced only when the emit reports a live subscriber; nothing is buffered, so a failed delivery leaves no duplicate.
- Fire composition (`Domain/Channels/FirePlanning.cs`) is shared with HA watches.
- **The fire report rides beside the prompt, never in it** (the delegation signs the prompt): without it 4 fires in 10 said nothing could reach the person.
