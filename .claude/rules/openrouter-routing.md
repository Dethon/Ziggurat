---
paths:
  - "Infrastructure/Agents/ProviderRoutingResolver.cs"
  - "Infrastructure/Agents/AgentSpecProjection.cs"
  - "Infrastructure/Agents/MultiAgentFactory.cs"
  - "Infrastructure/Agents/ChatClients/OpenRouter*.cs"
  - "Infrastructure/Agents/ChatClients/Lemonade*.cs"
  - "Infrastructure/Agents/ChatClients/*ChatGptPlan*.cs"
  - "Infrastructure/Agents/ChatClients/PersistentReasoning.cs"
  - "Domain/DTOs/ChatGptPlan.cs"
  - "Domain/Agents/ModelAccess.cs"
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
- **OpenAI's models from GPT-6.2 on read `instructions` after the input and never cache them**: `LeadingInstructions` sends those as the first `developer` message, on OpenRouter and a plan alike (after a plan's tools and a persistent request's deadline). Every other model keeps the field.
- A shared routing session has our own window because OpenRouter releases one only after 60 idle minutes.
- A 429 is waited out (`Retry-After` verbatim); `maxRetries: 0` disables that too. A mid-stream 429 is retried by nothing.

## A household's ChatGPT plan

- **The plan pays first for the models OpenAI lists for it; OpenRouter takes over** at its limit, refused or out of reach (user's decision, 2026-12-13). **Sound a model read never sends a turn there** (2026-12-23): the conversation is cached with the plan, so the sound is left out of what the plan is sent and written down by a model asked apart (`SoundListener`, `virtual-filesystem.md`). With no key to fall back on, the person is told (`RefusalAnswers.PlanLimitReached`/`PlanRefused`), never retried.
- **An overload with nobody else to ask is waited out** (`AnswerSoFar`; user's decision, 2026-12-24): ten times, three seconds longer each, on one count for the whole answer, whether it came before the first word, over a thought or in the middle of words (carried on as a lost line's are), and for `/compact`. A plan's overload told by a status is said as one told in the stream, so the pipeline's own retries never multiply it; OpenRouter's keeps the pipeline's three. `server_error` is asked again as often as a lost line.
- **An owner may keep OpenRouter from answering for OpenAI's models while there is a plan** (`ChatGptPlan.AllowsOpenRouter`, on by default, the Keys page; user's decision, 2026-12-24): no `openai/` model of a turn, a worker or a memory call goes there whatever the plan does, with a key or none; one the plan does not have is not offered. `ModelAccess.OpenRouterServes` is the one judgment of it. A sign-in OpenAI ended keeps the plan told, under no sign-in, so its calls are refused rather than billed. **Writing sound down is not touched by it** (`SoundListener`): it stands in for no plan.
- **`ModelAccess` is the one judgment of what a household can pay for**: the picker, the patch whitelist and what runs in an unpayable model's place all ask it, so none offers what another refuses.
- **An answer that failed after it began is not asked for again**, the two above apart: a limit told in the stream before any output goes to OpenRouter; after, it is the turn's failure (`AnswerFailedException`, thrown, so the turn is kept as a failed one) and only the next call goes elsewhere. Three failures end nothing (`TemporaryError`, `chat-hub.md`): one waited out, any other with nothing said after a tool result, which is an empty reply and asked for once more, and one after a finished call leaves the call made. A conversation's summary is the exception, shown to nobody until whole: broken off, it is asked for once more, and what came of it is dropped.
- **An answer whose connection was lost is taken up where it stopped, on every hosted route** (`AnswerSoFar`; user's decision, 2026-12-23), as often as any request is retried: the words shown go back with Continue's ask and what follows is the same message, a finished call is made, and with nothing said it is asked the same again. A thought the line took is ended with a seal of our own and never sent or kept (`LostThought`): joined to the next one it went back as one thought's id under another's seal, which OpenAI refuses on every later request. Half a JSON answer stays a failure, and a host asked nothing twice (Lemonade) has nothing taken up. A plan lost before its first word is asked once more before OpenRouter is, which would read the conversation uncached.
- **Sealed reasoning opens only for the account it was sealed for**: the plan's is marked with its sign-in on the way in, and each side is sent its own alone. A marked seal must never reach OpenRouter.
- OpenAI takes fewer fields on a plan than on a key, and function tools only as an `additional_tools` input item: `ChatGptPlanWire` is the one place that knows.
- **The context window OpenAI lists for a plan is not where it refuses**: Luna and Astra, listed at 272,000, each took 791,745 input tokens (one account, 2026-12-13). So no conversation is trimmed to it, key or none. How a plan words a request too long is unseen, so `ContextOverflow` does not read it.
- **A conversation is asked over one WebSocket, each request saying only what is new** (`ChatGptPlanSocket`, `chatGptPlan.webSocket`; probed on a plan 2026-12-23): HTTP uploads the whole conversation every round. OpenAI holds the last answer with its line and nowhere else, so a request goes on from it only where it begins item for item with what that answer read and said and is asked the same way; anything else goes whole, and the log says why. **So whatever rewrites a sent conversation costs a whole upload as well as the cached prompt.** `ChatGptPlanWire.SaidOf` is what makes an item OpenAI wrote and the agent's copy of it the same. A line OpenAI drops is replaced once, whole; where none opens the plan is asked over HTTP for five minutes. A persistent request's deadline and time stay behind in what OpenAI holds and are said again after what is new.
- **The `session-id` header is what finds the cached prompt**; `prompt_cache_key` alone reused 18% where the header and it reused 68%.
- Jev is never paid by a plan.

## Persistent reasoning

GPT 6.3 Astra's, in beta at OpenAI; both hosts probed 2026-12-14. `PersistentReasoning` is the one place that knows either shape.

- **It is an effort of the models configured to take it** (`patchableModels[].efforts`), offered in the picker beside the common ones while such a model is picked. Any other model is asked for `max`: OpenRouter refuses a request for an effort it does not know.
- **OpenRouter**: `reasoning.experimental.persistent.deadline` `24h`, no effort, and the hosted `clock` tool. **A request with an answer in it needs a `reasoning_deadline` item before that answer**, or OpenAI refuses it; a `configuration_update` in the input does not stand in for one, and OpenRouter refuses it where the top-level setting or the clock is missing. The deadline is whatever the request states (an invented id is taken), and mid-turn the one in force must lie within the next 24 hours.
- **So every persistent request restates one constant deadline first and renews it last** (`configuration_update`), and the client keeps none of the items a persistent answer adds: a request at a fixed effort that carries one is refused.
- **A ChatGPT plan** lists `persistent` among the model's efforts and takes it as `reasoning.effort: "disabled"`; it refuses the `clock` tool and the effort names `persistent` and `ultra`. It keeps no deadline or clock, so **the host states both there and nowhere else**, as `developer` items in Codex's spelling, both last in every request: neither reads the same twice, and stated anywhere earlier a change has everything after it billed again as new. The developer items are unprobed on a plan from here; Codex's own session files show it sending them.
- **The effort is a wire switch; what makes a turn persist is what the model is told** (`PersistentTurnNote`, both hosts): a note on the sent copy, never the instructions, since the effort is picked per message. **Said once, ahead of the message the mode began with, and a line ahead of the first message after it says it is over** (Codex's shape), never beside each turn: a note that moves costs the prompt cache. Where the mode changed is read off each turn's own messages, on which the agent keeps the model and the effort's name; a user-role message with no model is the host's and is passed over. A message no longer read (`/compact`'s summary stands for it, or the window cut it) says nothing: the mode's next one is told the rules again. Its wording is unmeasured.
- **A turn whose conversation grew past `openRouter.compactAtTokens`, or its model's own (`patchableModels[].compactAtTokens`, which must fit under that model's real window with the ask), is asked at any effort for its own summary and carries on from it** (`CompactedConversation`): a view of the sent copy, the stored conversation whole. The summary ends on a tool call's id or a kept message's name, never a count or a place (edits, forks and rerolls move those), and one whose end is gone is ignored. Every later turn of the conversation reads through it, **and one written mid-turn keeps that turn's own message after it for good**, not only while the turn runs: the next message's request must begin as the turn's last did, or the long turn's tail is billed again as new. **The summary is read after the person's own latest messages it covers, word for word** (`PersonsWordsTokens`, newest first, the oldest kept cut in the middle; never Continue's ask or `/compact`), chosen of what it covers so the prefix holds until the next. Three things write one: a turn past the size, once it has finished a round of tools; a turn's first request past the size where the turns before weigh at least half of it, which ends it with the turn before by that turn's message's name and holds none of this turn's messages (shown on the page nowhere: the turn has no call yet); and the person's own `/compact`, which runs as a queued turn the host answers (never the pump's: it is a paid call on the conversation's client) and ends its summary with that turn, by the name the group gave the ask. **A worker's kept run is read through a summary of its own, at the same sizes** (its model is its parent's), kept beside the run under the run's key (`AgentSpec.OwnHistory`) and never its parent's conversation's; the task it was handed is the person's words there. One written mid-run is marked on the worker's own call (`chat-hub.md`), and a run nothing keeps has none. A summary that does not come, or is too short to be one, costs the turn nothing but its wait and is logged: the window's cut is still the net. **A summary is waited on for its own time** (`openRouter.summaryAnswerTimeout`), not a turn's hundred seconds: the model thinks the whole conversation over in silence, and a wait that ran out is not begun again. A fork starts with none; its copies of the runs keep theirs (a run is copied whole). Wording unmeasured, and the request's shape at the persistent effort (with `tool_choice: none`) unprobed on OpenRouter; a plan takes it.
- **OpenRouter serves a persistent request on OpenAI's endpoints alone** whatever the routing allows (Bedrock pinned is a 400), so a routing that leaves OpenAI out refuses the turn.
- A turn's deadline never binds here: each request renews it. Nothing bounds how long a persistent turn runs but the turn's own stop.
- A six-minute turn on each host went no longer than 5 s without a byte (OpenRouter sends a comment line twice a second), so the hosted read timeout holds.

## Lemonade

- **A box is its household's**: a patch naming another box's model is refused. A non-home box is a public https address (the agent dials from inside the deployment); a `throughKit` box rides the household's tunnel.
- Lemonade failures throw from the wire so the retry policy never re-sends a turn, worded so WebChat's transient-error filter cannot swallow them.

## Provider quirks

- **DeepSeek sometimes writes a tool call as DSML text** on every provider, so no pin avoids it; `DsmlToolCalls` reads a whole block back as calls.
- **An empty reply after a tool result is asked for once more**: providers drop a generated call now and then (Pearl Research on prod, finish `stop`, no word).
- **Muse Ember takes reasoning back sealed only**: a `reasoning` input item keeps `encrypted_content` and loses its summary, and one with nothing sealed is not sent. Every other model keeps the summary.
