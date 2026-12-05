# 05 — A private workspace per conversation, and the household's shared folder

Status: needs-triage
Blocked by: 04

In the file tools' per-call view and in the command's namespace alike, under one spelling the prompt
can teach. A conversation's file tools and commands reach its own workspace and the shared folder;
another conversation's workspace is not there. The trash and the adopt queue become the
conversation's. Attachments land in the conversation's workspace.

Decided: `HOME` is the private workspace, with pip's, npm's and the model caches pointed into the
shared folder by the command's environment. A schedule's or watch's fire also reaches the workspace
of the conversation that wrote it, so the schedule has to remember that conversation and carry it
on each fire — a required field, as the conversation itself is.

New mounts need their AppArmor lines. The prompt, the skill, `ExecReach.Workspace`, the compose
`PATH` entry for the home's `.local/bin` and the apps skill's `~/apps/<slug>` all name the one
workspace today; app projects belong in the shared folder.

Found while doing 04:

- A built app's page calls arrive as `outside-a-conversation`, so every one of an agent's app pages
  shares one key. Decide whether that is one workspace, or the shared folder alone.
- A skill's `preload-reads` are made with no caller (`SkillPreloadReads`), so one naming a sandbox
  path is refused today. No shipped skill does.
- Landing still spells its directory `uploads/<conversation with : as ->/`; in the conversation's
  own workspace that segment is redundant.
