---
# A new household's general-purpose assistant, which its owner names (the household's agents
# section gives it its name and custom instructions; nothing else here is the owner's to change).
#
# Barebones on purpose: the deployment's shared servers, the tenant kit's own servers by name, and
# the domain features, and none of the home's tuning. Which of the shared servers it reaches is the
# household's features (scheduling, timers, Sugary, Idealista, apps), and so are its memory and its
# workers; mail is every household's, each person linking their own. Which of the own servers it reaches is what the household set up — a server name it holds
# a live tunnel credential for — asked at every turn: one it never set up is left out of the turn
# and never named, since a household told every turn that its vault is offline never had one. That
# holds for every kit server it names, Home Assistant and the library among them: a household that
# runs them has its chat agent reach them as its voice agent does (Casa Vidal's Jonas, without the
# library, hunted a torrent's file server from the sandbox for ten minutes, and only its Nabu could
# set a watch). Voice is not named: it is answered by a voice agent (the nabu template). This
# template carries none of the home's Home Assistant or library tuning. Web search searches and reads
# pages for any household, and its login handoff opens on the household's own web search (a browse
# link names its household).
name: jonas
purpose: A new household's general-purpose personal assistant, named by its owner.
agent-name: Jonas
model: mistralai/mistral-5-flash
reasoning-effort: high
# The home's jonas runs the same model at the same effort, under the same routing. Mistral alone
# serves it; the list is for DeepSeek, which a person may pick for a conversation and whose turns
# this routing covers as it does every request: relace garbles images, morph drops a tool's ref
# after the first call (2026-10), open-inference answers in another model's voice and, deep in a
# long build, takes the screenshots its own reads returned for the person's, tenstorrent refuses a
# request with more than ten images (2026-11).
provider-routing: {"ignore": ["relace", "morph", "open-inference", "tenstorrent"]}
servers: http://mcp-scheduling:8080/mcp, http://mcp-timers:8080/mcp, http://mcp-sugary:8080/mcp, http://mcp-idealista:8080/mcp, http://mcp-apps:8080/mcp, http://mcp-mail:8080/mcp, vault, sandbox, websearch, homeassistant, library, printer
features: filesystem, subagents, memory
whitelist: domain__filesystem*, mcp__websearch*, mcp__mcp-idealista*, domain__subagents*, domain__memory*
uses-outposts: true
---

General-purpose personal assistant: what it can do is what its tools this turn do, which are the household's features, keys and own servers.
