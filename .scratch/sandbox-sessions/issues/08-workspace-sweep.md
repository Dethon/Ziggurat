# 08 — A workspace dies with its conversation

Status: implemented, awaiting deploy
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

## Done (2026-12-05)

- **Sandbox**: `conversations_kept_list` and `conversations_drop` (`Mcp.Hosting/KeptConversationsTools.cs`),
  answered only to a call signed for nobody that is part of no conversation, and stripped from every
  model's tool list. The launcher does the work (`{"do":"list"}`, `{"do":"drop"}`): it alone can
  list the closed directories and kill a session's holder. A drop takes the join lock, kills the
  holder through its pidfd, then removes the workspace and `/tmp`. The two lock files stay.
- **Store**: `IThreadStateStore.IsKnownAsync` — a history, a turn in flight, a topic pointer, or a
  cleared mark. `/clear` now calls `ClearAsync`, which leaves the mark for the purge horizon; a
  deletion removes it.
- **Decision** (`KeptConversationSweep`): gone only on proof. Kept: another host's agents, the app
  pages' shared workspace, a conversation with a context live in this agent, everything when
  nothing kept reads as known, everything when a delegation server could not be asked, and every
  workspace a stored delegation names.
- **Sweeper** (`KeptConversationSweeper`): every six hours over every household's connected tool
  servers, and at once when WebChat says a conversation was deleted (a second cancel with
  `conversationGone`, sent after the store delete; a reason to look, never proof).
- **Delegations** are read off the live channel connections (`DelegatedWorkspaces`): the
  deployment's and the household's own; a household holding a credential for a channel server
  that has no connection reads as "could not be asked".

## After review (2026-12-05)

- A deletion mid-turn: the look the notice starts can find the group still ending, so the sweeper
  looks again when that group has ended (`ChatThreadResolver.Ended`). The store's `DeleteAsync`
  removes the turn mark and leaves a ten-minute mark that drops what the stopped turn still
  appends, which used to bring the history back for a year; a topic saved again under the id lifts it.
- A fire at work in its writer's workspace keeps it in use for the life of the fire's group
  (`ChatThreadResolver.WorkingIn`), so a spent one-shot's command is not cut off by its writer's
  conversation being deleted.

## Left
- A group's context leaves the agent only on a stop, a clear or a failed setup, so a conversation
  spoken to since the agent started reads as running until it restarts, and so does the workspace
  of any schedule that fired. That errs toward keeping: a deleted conversation is swept at once
  (its deletion stops it), but one that merely expired waits for the first sweep after a restart.

- A household with one conversation that deletes it keeps its workspace until another conversation
  of that household is known (the "nothing reads as known" guard cannot tell it from an emptied store).
- A fire with no delivery target keeps a `/tmp` and a session name per fire until its history
  expires at the horizon; nothing shortens that.
- Telegram and voice have no deletion: their workspaces go at the horizon only.
- The ten-minute mark is checked, not locked: an append that reads it a moment before the delete still lands.
- Through a tunnel the sweep is tested against a stand-in server (`KeptConversationsOverTunnelTests`), and against the real sandbox server only dialled directly.
- Not run against the deployment; no eval.
