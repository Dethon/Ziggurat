# 09 — What the existing home becomes

Status: needs-info
Blocked by: 05

A home in use holds tens of GB of one shared workspace. The obvious reading is that it becomes the
shared folder as it stands, with nothing moved or deleted; the user confirms before any deploy that
changes where it is mounted.

As built in 05 (2026-12-05): the mount does not move. The home stays at `/home/sandbox_user` and is
the shared folder; nothing in it is moved or deleted. What changes for it is that a command's `~` is
no longer it, so `~/apps/<slug>` projects and `~/.local` installs are found at their full path (the
home's `.local/bin` stays on `PATH`). The user still confirms before the deploy.
