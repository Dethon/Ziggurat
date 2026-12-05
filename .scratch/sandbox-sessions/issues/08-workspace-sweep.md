# 08 — A workspace dies with its conversation

Status: needs-triage
Blocked by: 05

Decided: at the conversation's purge horizon and at once on deletion; the shared folder never.

Decided: the agent tells it. A sandbox tool lists the workspaces by conversation and another drops
one; a sweeper in the agent, which can ask whether a conversation exists (`IThreadStateStore`),
drops those that are gone. A workspace a live schedule or watch names as its creator's is kept. A
conversation the agent cannot answer for is alive, as WebChat's sweeper has it. A deletion in
WebChat reaches the agent today only as a cancel; it has to say which conversation went.

Since 06, a gone conversation also has a session (kill its holder, whose pid is in
`/run/sandbox/sessions/<key>.held` and is believed only while that file's lock is held), a `/tmp`
directory under `/run/sandbox/tmp/<key>`, and two lock files. Since 05, the workspaces a live
schedule or watch names are inside its stored delegation (`Delegation.Unverified(token).Workspace`).
