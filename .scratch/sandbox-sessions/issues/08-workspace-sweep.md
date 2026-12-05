# 08 — A workspace dies with its conversation

Status: needs-triage
Blocked by: 05

Decided: at the conversation's purge horizon and at once on deletion; the shared folder never.

Decided: the agent tells it. A sandbox tool lists the workspaces by conversation and another drops
one; a sweeper in the agent, which can ask whether a conversation exists (`IThreadStateStore`),
drops those that are gone. A workspace a live schedule or watch names as its creator's is kept. A
conversation the agent cannot answer for is alive, as WebChat's sweeper has it. A deletion in
WebChat reaches the agent today only as a cancel; it has to say which conversation went.
