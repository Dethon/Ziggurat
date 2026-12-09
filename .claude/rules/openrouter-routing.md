---
paths:
  - "Infrastructure/Agents/ProviderRoutingResolver.cs"
  - "Infrastructure/Agents/AgentSpecProjection.cs"
  - "Infrastructure/Agents/MultiAgentFactory.cs"
  - "Infrastructure/Agents/ChatClients/OpenRouter*.cs"
  - "Infrastructure/Agents/ChatClients/Lemonade*.cs"
  - "Infrastructure/Agents/ChatClients/HostRoutingChatClient.cs"
  - "Infrastructure/Agents/ChatClients/DsmlToolCalls.cs"
  - "Domain/DTOs/ProviderRouting.cs"
  - "Agent/appsettings*.json"
---

# OpenRouter provider routing

- **An agent's `providerRouting` replaces the global one wholesale, never field by field.**
- **`{}` binds to null and inherits the global**; opt back to balanced with `{"allowFallbacks": true}`. Balanced is no object, so the global ships unset.
- **`order` costs the prompt cache** (it turns off sticky routing); `sort` does not. Prefer `only` + `sort`. Advisories warn, never throw: the same path serves runtime-created agents.
- A subagent names no model or routing; it takes the parent's.
- A strict `json_schema` adds `require_parameters: true` (ADR 0044); a Lemonade body has no `provider` node.
- **`cache_control` is stamped for `anthropic/` ids only**: sent to others it left GLM's and Mistral's second request uncached more often.
- A shared routing session has our own window because OpenRouter releases one only after 60 idle minutes.
- A 429 is waited out (`Retry-After` verbatim); `maxRetries: 0` disables that too. A mid-stream 429 is retried by nothing.

## Lemonade

- **A box is its household's**: a patch naming another box's model is refused. A non-home box is a public https address (the agent dials from inside the deployment); a `throughKit` box rides the household's tunnel.
- Lemonade failures throw from the wire so the retry policy never re-sends a turn, worded so WebChat's transient-error filter cannot swallow them.

## Provider quirks

- **DeepSeek sometimes writes a tool call as DSML text** on every provider, so no pin avoids it; `DsmlToolCalls` reads a whole block back as calls.
- **An empty reply after a tool result is asked for once more**: providers drop a generated call now and then (Pearl Research on prod, finish `stop`, no word).
- **Muse Ember takes reasoning back sealed only**: a `reasoning` input item keeps `encrypted_content` and loses its summary, and one with nothing sealed is not sent. Every other model keeps the summary.
