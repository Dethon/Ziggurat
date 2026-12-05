# 05 — A private workspace per conversation, and the household's shared folder

Status: in-progress
Blocked by: 04 (resolved)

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

## Done (2026-12-05)

- **Spelling:** the workspace is `/sandbox/workspace` (`/workspace` in a command, its `HOME`); the
  shared folder is the existing home, `/sandbox/home/sandbox_user`, untouched. Workspaces are kept in
  a second volume at `/workspaces/<key>` (`SANDBOX_WORKSPACES_PATH`).
- **Commands:** the unit bind-mounts the conversation's directory at `/workspace` or fails the exec.
  `/workspaces` is the server uid's, mode 0300.
- **File tools:** `SandboxFileSystem`'s per-call view (`ConversationWorkspace`).
- **Trash** follows the file. **The adopt queue stays one**: adopting is a chown of named paths to
  the command user, which carries nothing between conversations, and a write to the home must be
  adopted by whichever conversation's command runs next.
- **Caches:** `XDG_CACHE_HOME` and `npm_config_cache` point into the home. `PATH` has the workspace's
  `.local/bin`, then the home's.
- **Prompt, sandbox skill, apps skill** teach both places; app projects go in the home.
- **AppArmor:** the bind line parses (`apparmor_parser -Q`, 4.0.1) and is untried on prod, where
  the profile has to be installed again by hand before the deploy.

## Left

- **A fire's creator workspace.** Schedules and watches are written by several servers, each with a
  store of its own, and none remembers the conversation that wrote it. Its own slice.
- **App pages** keep the one workspace their `outside-a-conversation` key gives them (default taken,
  not asked): a page that must share files with turns uses the home. Ticket 08 must not sweep it by
  asking whether that conversation exists.
- **Landing** still spells `uploads/<conversation>/<message>/` inside the workspace; the redundant
  segment is left, since WebChat's own paths are spelled from the same helper.
- Until 06, a command reaches a running sibling's workspace through `/proc/<pid>/cwd`.
