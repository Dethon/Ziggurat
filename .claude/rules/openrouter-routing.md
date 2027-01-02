---
paths:
  - "Infrastructure/Agents/ProviderRoutingResolver.cs"
  - "Infrastructure/Agents/MultiAgentFactory.cs"
  - "Infrastructure/Agents/ChatClients/OpenRouter*.cs"
  - "Infrastructure/Agents/ChatClients/Lemonade*.cs"
  - "Infrastructure/Agents/ChatClients/ChatGptPlan*.cs"
  - "Infrastructure/Agents/ChatClients/AnswerSoFar.cs"
  - "Infrastructure/Agents/ChatClients/ConversationSummar*.cs"
  - "Infrastructure/Agents/ChatClients/ModelRequest.cs"
  - "Infrastructure/Agents/ChatClients/TurnInputs.cs"
  - "Infrastructure/Agents/ChatClients/SentConversation.cs"
  - "Infrastructure/Agents/ChatClients/PersistentReasoning.cs"
  - "Infrastructure/Agents/ChatClients/LeadingInstructions.cs"
  - "Infrastructure/Agents/ChatClients/HostRoutingChatClient.cs"
  - "Domain/Conversations/CompactedConversation.cs"
  - "Domain/Conversations/ConversationJson.cs"
  - "Domain/Prompts/PersistentTurnNote.cs"
  - "Domain/DTOs/ChatGptPlan.cs"
  - "Domain/DTOs/ProviderRouting.cs"
  - "Domain/Agents/ModelAccess.cs"
  - "Agent/appsettings*.json"
---

# Hosted models: routing, the ChatGPT plan, summaries

**A request begins byte for byte as the last one did**: whatever rewrites, moves or restamps something already sent costs the cached prompt, and on a plan a whole upload. New host notes go last, or once where they stay. Kept messages are written and read with `ConversationJson.Options` alone, or a tool's answer comes back in another shape.

## Routing

- **An agent's `providerRouting` replaces the global one wholesale.** `{}` binds to null and inherits it; opt back to balanced with `{"allowFallbacks": true}`.
- **`order` costs the prompt cache** (it turns off sticky routing); `sort` does not. Prefer `only` + `sort`.
- A subagent names no model or routing; it takes the parent's.
- `cache_control` is stamped for `anthropic/` ids only: it made GLM and Mistral miss more often.
- OpenAI's models from GPT-6.2 on never cache `instructions`: `LeadingInstructions` sends them as the first `developer` message.
- A mid-stream 429 is retried by nothing.

## A household's ChatGPT plan

- **The plan pays first for the models OpenAI lists for it; OpenRouter takes over** at its limit, refused, out of reach or silent twice before a word (user's decisions, 2026-12-13/27), unless an owner forbids it for OpenAI's models (`ChatGptPlan.AllowsOpenRouter`, 2026-12-24). **Sound a model read never moves a turn there** (2026-12-23).
- **`ModelAccess` is the one judgment of what a household can pay for**: picker, patch whitelist and fallback all ask it.
- An overload with nobody else to ask is waited out, and an answer whose connection was lost, or whose host went silent, is taken up where it stopped (`AnswerSoFar`; user's decisions, 2026-12-23/24/27). Any other failure after words is the turn's.
- **Sealed reasoning opens only for the account it was sealed for**: the plan's is marked with its sign-in, and must never reach OpenRouter.
- **The context window OpenAI lists for a plan is not where it refuses** (listed 272,000, took 791,745; 2026-12-13): no conversation is trimmed to it. How a plan words a request too long is unseen.
- **The `session-id` header is what finds the cached prompt**: `prompt_cache_key` alone reused 18%, both 68%.
- Jev is never paid by a plan.

## Persistent reasoning (GPT 6.3 Astra; beta, probed 2026-12-14)

- `PersistentReasoning`'s header has each host's shape; a request at a fixed effort carrying a persistent answer's items is refused.
- Any model not configured for it is asked for `max`: OpenRouter refuses a request for an effort it does not know.
- **OpenRouter serves it on OpenAI's endpoints alone**, so a routing that leaves OpenAI out refuses the turn.
- **What makes a turn persist is what the model is told** (`PersistentTurnNote`), said once where the mode began, never beside each turn. Only a message that reached work in progress has a line of its own, which one sent after a stop must never have: the model cannot tell the two apart (user's decision, 2027-01-02).
- Unprobed or unmeasured: the note's and the summary's wording; the plan's `developer` items; a summary at this effort through OpenRouter.

## Summaries

- **A summary is a view of the sent copy; the stored conversation is whole.** It ends on a call's id or a kept message's name, never a count or a place (edits, forks and rerolls move those).
- **A skill it covers is read ahead of it word for word**: `SkillLoadTool.LoadedIn` and the base prompt both count on a loaded skill staying.
- It names `/conversation` only where the turn's session mounts it (`ConversationFileSystem.OptionsKey`), never otherwise.
- One written mid-turn keeps that turn's own message after it for good. A worker's run has its own, kept under the run's key.
- `patchableModels[].compactAtTokens` must fit under that model's real window with the ask.

## Lemonade

- **A box is its household's**: a patch naming another's model is refused. A non-home box is a public https address or rides the household's tunnel.
- Its failures throw from the wire, so the retry policy never re-sends a turn, worded so WebChat's transient-error filter cannot swallow them.

## Provider quirks

- DeepSeek sometimes writes a tool call as DSML text on every provider, so no pin avoids it (`DsmlToolCalls`).
- An empty reply after a tool result is asked for once more: providers drop a generated call now and then.
- Muse Ember takes reasoning back sealed only: its item loses its summary, and one with nothing sealed is not sent. Every other model keeps the summary.
